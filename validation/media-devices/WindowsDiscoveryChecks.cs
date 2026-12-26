#if WINDOWS
using System.Runtime.InteropServices;
using HaishinKit.Mixer.Devices;
using static HaishinKit.Mixer.Devices.MediaDeviceFailure;
using static HaishinKit.Mixer.Devices.MediaDeviceKind;

// Run in a separate process. The resolver only redirects the SDK's endpoint imports.
internal static class WindowsDiscoveryChecks
{
    private enum Scenario { Ok, BadIds, BadLabels, Cameras, Microphones, Startup, Speakers, Item }
    private delegate void Configure(Scenario scenario);
    private delegate int Complete();

    internal static void Run(string path)
    {
        nint stub = NativeLibrary.Load(Path.GetFullPath(path));
        NativeLibrary.SetDllImportResolver(typeof(MediaDevices).Assembly, (name, _, _) =>
            name is "ole32.dll" or "mfplat.dll" or "mf.dll" ? stub : 0);
        var configure = Marshal.GetDelegateForFunctionPointer<Configure>(NativeLibrary.GetExport(stub, "configure"));
        var complete = Marshal.GetDelegateForFunctionPointer<Complete>(NativeLibrary.GetExport(stub, "complete"));

        MediaDevice[] cameras = [new("mf:c0", "C0", Camera), new("mf:c1", "C1", Camera), new("mf:c2", "C2", Camera)];
        MediaDevice[] mics = [new("mf:m0", "M0", Microphone), new("mf:m1", "M1", Microphone), new("mf:m2", "M2", Microphone)];
        MediaDevice[] speakers = [new("wasapi:s0", "S0", Speaker), new("wasapi:s1", "S1", Speaker), new("wasapi:s2", "S2", Speaker)];
        Verify(Scenario.Ok, [.. cameras, .. mics, .. speakers]);
        Verify(Scenario.BadIds, [cameras[0], cameras[2], mics[0], mics[2], speakers[0], speakers[2]],
            (Camera, EnumerationFailed), (Microphone, EnumerationFailed), (Speaker, AccessDenied));
        // The microphone has no name attribute. Only the explicit property failures are diagnostics.
        Verify(Scenario.BadLabels, [
            cameras[0], cameras[1] with { Name = "c1" }, cameras[2],
            mics[0], mics[1] with { Name = "m1" }, mics[2],
            speakers[0], speakers[1] with { Name = "s1" }, speakers[2]],
            (Camera, AccessDenied), (Speaker, AccessDenied));
        Verify(Scenario.Cameras, [.. mics, .. speakers], (Camera, AccessDenied));
        Verify(Scenario.Microphones, [.. cameras, .. speakers], (Microphone, AccessDenied));
        Verify(Scenario.Startup, speakers, (Camera, AccessDenied), (Microphone, AccessDenied));
        Verify(Scenario.Speakers, [.. cameras, .. mics], (Speaker, AccessDenied));
        Verify(Scenario.Item, [.. cameras, .. mics, speakers[0], speakers[2]], (Speaker, AccessDenied));
        Console.WriteLine("PASS: Windows endpoint parity, partial failures, independent providers and COM cleanup.");

        void Verify(Scenario scenario, MediaDevice[] expected, params (MediaDeviceKind, MediaDeviceFailure)[] errors)
        {
            configure(scenario);
            var devices = MediaDevices.ListDevices();
            if (!devices.SkipWhile(d => d.Kind == Screen).SequenceEqual(expected) || complete() == 0)
                throw new IOException($"Unexpected ListDevices choices or COM cleanup for {scenario}.");
            configure(scenario);
            var result = MediaDevices.DiscoverEndpoints();
            if (!result.Devices.SequenceEqual(expected) || complete() == 0)
                throw new IOException($"Unexpected DiscoverEndpoints choices or COM cleanup for {scenario}.");
            if (!result.Diagnostics.Select(d => (d.Kind, d.Reason)).SequenceEqual(errors) ||
                result.Diagnostics.Any(d => d.Error == null || d.Backend != (d.Kind == Speaker ? "WASAPI" : "Media Foundation")))
                throw new IOException($"Unexpected endpoint diagnostics for {scenario}.");
        }
    }
}
#endif
