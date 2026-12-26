using HaishinKit.Mixer.Devices;
using System.Diagnostics;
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

    // Use the same fixture for Linux portal and macOS picker entry points. The Linux
    // discovery probe also needs libhkscreen.so on LD_LIBRARY_PATH.
    internal static async Task CheckPickerAsync(string path)
    {
        nint stub = NativeLibrary.Load(Path.GetFullPath(path));
        _ = NativeLibrary.GetExport(stub, "hk_portal_test_stub");
        NativeLibrary.SetDllImportResolver(typeof(DesktopCapture).Assembly,
            (name, _, _) => name is "hkscreen" or "hkscreenmac" ? stub : 0);
        Environment.SetEnvironmentVariable("WAYLAND_DISPLAY", "wayland-validation");
        const string single = "portal", multiple = "portal:multiple";
        static async Task Check(string id, int rate, bool sourceSize)
        {
            var device = new MediaDevice(id, "Synthetic picker", MediaDeviceKind.Screen);
            int frames = 0;
            void Receive(HaishinKit.Mixer.Screens.ScreenFrame _) => frames++;
            await using var session = sourceSize ? MediaDeviceSession.ScreenAtSourceSize(Receive, rate)
                : MediaDeviceSession.Screen(Receive, 2, 2, rate);
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(16));
            var elapsed = Stopwatch.StartNew();
            await session.SwitchAsync(device);
            try
            {
                await session.Completion.WaitAsync(limit.Token);
                if (rate is not (22 or 23) || frames != 1)
                    throw new InvalidOperationException($"Unexpected normal completion at {rate} fps ({frames} frames).");
            }
            catch (IOException error) when (rate == 21 && error.Message == "Sharing declined." && frames == 0) { }
            catch (TimeoutException) when (rate is 24 or 25 && frames == 0)
            {
                if (elapsed.Elapsed < TimeSpan.FromSeconds(rate == 24 ? 11 : 10))
                    throw new InvalidOperationException("Picker setup counted towards the first-frame wait.");
                if (DesktopCapture.PortalRestoreStore == null)
                {
                    await session.SwitchAsync(device);
                    var retry = session.Completion;
                    await Task.Delay(150, limit.Token);
                    if (retry.IsCompleted) throw new InvalidOperationException("Picker failed to restart.");
                    await session.SwitchAsync(null).WaitAsync(limit.Token);
                    await retry;
                }
            }
            if (elapsed.Elapsed < TimeSpan.FromSeconds(10))
                throw new InvalidOperationException($"Picker exited too early at {rate} fps.");
        }

        // Long-running selection, idle before/after the start marker, and no first frame
        // after delayed and immediate stream starts. Rate selects the scenario in portal-stub.c.
        await Task.WhenAll(Check(single, 21, true), Check(single, 22, true), Check(single, 23, false),
            Check(single, 24, false), Check(OperatingSystem.IsLinux() ? multiple : single, 25, true));
        if (OperatingSystem.IsLinux())
        {
            var store = new PortalValidation();
            store.tokens[multiple] = "many";
            DesktopCapture.PortalRestoreStore = () => store;
            try
            {
                await Check(multiple, 25, true);
                if (store.tokens[multiple] != "renewed") throw new Exception("The restore token was not replaced.");
            }
            finally { DesktopCapture.PortalRestoreStore = null; }
        }
        Console.WriteLine("PASS synthetic screen picker selection, refusal, first-frame timeout, idle, restart and stop.");
    }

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
