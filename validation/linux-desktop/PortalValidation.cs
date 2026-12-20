using HaishinKit.Mixer.Devices;
using System.Runtime.InteropServices;

internal sealed class PortalValidation : IPortalRestoreStore
{
    readonly Dictionary<string, string> tokens = [];
    bool fail;
    int takes;
    public string? Take(string id)
    {
        takes++;
        return tokens.Remove(id, out var value) ? value : null;
    }

    public void Save(string id, string token)
    {
        if (fail) throw new InvalidOperationException("Save failed");
        tokens.Add(id, token);
    }

    [DllImport("hkscreen")] static extern int hk_portal_test_stub();

    internal static async Task Run(bool legacy)
    {
        // Ensure these tests never invoke a real screen picker.
        if (hk_portal_test_stub() != (legacy ? 1 : 2)) throw new Exception("Unexpected portal test bridge.");
        Environment.SetEnvironmentVariable("WAYLAND_DISPLAY", "wayland-validation");
        const string single = "portal", multiple = "portal:multiple";
        var store = new PortalValidation();
        static void Capture(string id, int width)
        {
            int actual = 0;
            DesktopCapture.Read(id, 30, frame => actual = frame.Width, default);
            if (actual != width) throw new Exception("Unexpected portal callback.");
        }

        if (!DesktopCapture.IsAvailable || DesktopCapture.SupportsPortalRestore == legacy ||
            DesktopCapture.ListDevices().Count != (legacy ? 1 : 2))
            throw new Exception("Incorrect portal capability discovery.");
        Capture(single, 2);
        if (!legacy) Capture(multiple, 4);
        foreach (var device in DesktopCapture.ListDevices())
        {
            (int, int) actual = default;
            void Receive(HaishinKit.Mixer.Screens.ScreenFrame frame) => actual = (frame.Width, frame.Height);
            async Task CheckSize(MediaDeviceSession session, (int, int) expected)
            {
                await using var capture = session;
                actual = default;
                await session.SwitchAsync(device);
                await session.Completion.WaitAsync(TimeSpan.FromSeconds(5));
                if (actual != expected) throw new Exception($"Portal frame size {actual}, expected {expected}.");
            }
            await CheckSize(MediaDeviceSession.Screen(Receive), (1280, 720));
            await CheckSize(MediaDeviceSession.Screen(Receive, 8, 6), (8, 6));
            await CheckSize(MediaDeviceSession.ScreenAtSourceSize(Receive), (device.Id == single ? 2 : 4, 2));
            await CheckSize(MediaDeviceSession.ScreenAtSourceSize(Receive, 30, maxDimension: 2), (2, 2));
        }
        DesktopCapture.PortalRestoreStore = () => store;
        try
        {
            if (legacy)
            {
                Capture(single, 2);
                if (store.takes != 0) throw new Exception("Old bridge consumed a token.");
                try { Capture(multiple, 4); throw new Exception("Unsupported multiple selection."); }
                catch (NotSupportedException) { }
                return;
            }

            Capture(single, 2);
            Capture(multiple, 4);
            if (store.tokens[single] != "single" || store.tokens[multiple] != "many")
                throw new Exception("Fresh selection failed.");
            Capture(multiple, 4);
            if (store.tokens[single] != "single" || store.tokens[multiple] != "renewed")
                throw new Exception("Single-use restore failed.");
            store.tokens.Remove(multiple);
            Capture(multiple, 4);
            if (store.tokens[multiple] != "many") throw new Exception("Reselect failed.");
            store.fail = true;
            try { Capture(single, 2); throw new Exception("Token callback exception lost."); }
            catch (InvalidOperationException e) when (e.Message == "Save failed") { }
        }
        finally { DesktopCapture.PortalRestoreStore = null; }
    }
}
