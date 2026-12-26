using System.Runtime.InteropServices;
using HaishinKit.Mixer.Devices;
using static HaishinKit.Mixer.Devices.MediaDeviceFailure;
using static HaishinKit.Mixer.Devices.MediaDeviceKind;

internal static class MacDiscoveryChecks
{
    private enum Scenario { Ok, AudioFailure, CaptureFailure, InputOnly, Changed, NoDefault, BlankUid, UnknownUid, BlankList }
    [DllImport("hkmaccapture", EntryPoint = "legacy")]
    private static extern int Legacy();
    [DllImport("hkmaccapture", EntryPoint = "configure")]
    private static extern void Configure(Scenario scenario);
    [DllImport("hkmaccapture", EntryPoint = "complete")]
    private static extern int Complete(int endpointsOnly);
    [DllImport("hkmaccapture", EntryPoint = "playback_complete")]
    private static extern int PlaybackComplete([MarshalAs(UnmanagedType.LPUTF8Str)] string? expected, int pinned);

    internal static async Task Run()
    {
        MediaDevice camera = new("mac-camera:c0", "Camera", Camera);
        MediaDevice[] audio = [new("mac-audio-in:m0", "Mic", Microphone), new("mac-audio-out:s0", "Speaker", Speaker)];
        MediaDevice[] screens = [new("mac-screen:display:2", "Display", Screen), new("mac-screen:desktop", "Desktop", Screen),
            new("mac-screen:window:3", "Window", Screen)];

        bool legacy = Legacy() != 0;
        var system = MediaDevices.GetDefaultSpeaker(audio);
        if (system is not { Id: "default:mac", Kind: Speaker } ||
            MediaDevices.GetDefaultSpeaker([audio[0], audio[1] with { Kind = Microphone }, audio[1] with { Id = "pw:s0" },
                audio[1] with { Id = "mac-audio-out:" }, audio[1] with { Id = "mac-audio-out:s\0x" }]) != null)
            throw new IOException("Unexpected macOS system output choice.");
        await using var session = MediaDeviceSession.Speaker(_ => throw new InvalidOperationException("Unexpected PCM request."));
        await CheckPlayback(Scenario.Changed, system, legacy ? null : "s1");
        await CheckPlayback(Scenario.Changed, audio[1], "s0");
        await CheckPlayback(Scenario.NoDefault, audio[1], "s0");
        await CheckPlayback(Scenario.Ok, system, legacy ? null : "s0");
        await CheckPlayback(Scenario.InputOnly, system, null);
        var blank = audio[1] with { Id = "mac-audio-out: " };
        if (MediaDevices.GetDefaultSpeaker([blank]) != null) throw new IOException("Blank UID selected.");
        await CheckPlayback(Scenario.BlankList, system, null);
        Verify(Scenario.BlankList, [camera, .. screens, audio[0], blank], (Camera, AccessDenied), (Microphone, AccessDenied),
            (Speaker, legacy ? LibraryMissing : EnumerationFailed));
        foreach (var scenario in new[] { Scenario.NoDefault, Scenario.BlankUid, Scenario.UnknownUid })
        {
            await CheckPlayback(scenario, system, null);
            Verify(scenario, [camera, .. screens, .. audio], (Camera, AccessDenied), (Microphone, AccessDenied),
                (Speaker, legacy ? LibraryMissing : EnumerationFailed));
        }
        Console.WriteLine("PASS: macOS resolves each default at start, preserves explicit outputs and rejects unknown defaults.");
        (MediaDeviceKind, MediaDeviceFailure)[] missing = legacy ? [(Speaker, LibraryMissing)] : [];
        Verify(Scenario.Ok, [camera, .. screens, .. audio], [(Camera, AccessDenied), (Microphone, AccessDenied), .. missing]);
        Verify(Scenario.InputOnly, [camera, .. screens, audio[0]], (Camera, AccessDenied), (Microphone, AccessDenied));
        Verify(Scenario.AudioFailure, [camera, .. screens], (Camera, AccessDenied),
            (Microphone, EnumerationFailed), (Speaker, EnumerationFailed), (Microphone, AccessDenied));
        Verify(Scenario.CaptureFailure, audio, [(Camera, EnumerationFailed), (Camera, AccessDenied), (Microphone, AccessDenied), .. missing]);
        Console.WriteLine("PASS: macOS independent device lists, order, authorization, scan and release counts.");

        async Task CheckPlayback(Scenario scenario, MediaDevice choice, string? expected)
        {
            Configure(scenario);
            await session.SwitchAsync(choice);
            try { await session.Completion.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (IOException error)
            {
                if (PlaybackComplete(expected, choice == system ? 0 : 1) == 0)
                    throw new IOException($"Wrong output or lookup count for {scenario}, expected {expected ?? "no open"}.", error);
                if (expected == null && (!error.Message.Contains("default", StringComparison.OrdinalIgnoreCase) ||
                    legacy != (error.InnerException is EntryPointNotFoundException)))
                    throw new IOException("Missing default output diagnostic.", error);
                return;
            }
            throw new IOException("Expected a failed default lookup or a simulated open failure.");
        }

        static void Verify(Scenario scenario, MediaDevice[] expected, params (MediaDeviceKind, MediaDeviceFailure)[] errors)
        {
            Configure(scenario);
            var devices = MediaDevices.ListDevices();
            bool picker = OperatingSystem.IsMacOSVersionAtLeast(14);
            if ((picker && devices is not [{ Id: "portal", Kind: Screen }, ..]) ||
                !devices.Skip(picker ? 1 : 0).SequenceEqual(expected) || Complete(0) == 0)
                throw new IOException($"Unexpected ListDevices choices or bridge calls for {scenario}.");

            Configure(scenario);
            var result = MediaDevices.DiscoverEndpoints();
            if (!result.Devices.SequenceEqual(expected.Where(d => d.Kind != Screen)) || Complete(1) == 0 ||
                !result.Diagnostics.Select(d => (d.Kind, d.Reason)).SequenceEqual(errors))
                throw new IOException($"Unexpected DiscoverEndpoints choices, diagnostics or bridge calls for {scenario}.");
            if (result.Devices.Any(d => d.Kind == Speaker) && result.Diagnostics.SingleOrDefault(d => d.Kind == Speaker) is { } issue &&
                (result.GetStatus(Speaker) != MediaDeviceDiscoveryStatus.Partial || issue.Backend != "CoreAudio" ||
                 issue.Error is not IOException || !issue.Message.Contains("default", StringComparison.OrdinalIgnoreCase)))
                throw new IOException($"Unexpected default output diagnostic for {scenario}.");
        }
    }
}
