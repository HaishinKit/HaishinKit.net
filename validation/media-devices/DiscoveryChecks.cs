using System.Runtime.InteropServices;
using HaishinKit.Mixer.Devices;
using static HaishinKit.Mixer.Devices.MediaDeviceKind;

internal static class DiscoveryChecks
{
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidDataException(message);
    }

    internal static void Synthetic()
    {
        var scan = new EndpointDiscovery();
        scan.ProbeMac(Camera, () => [], () => 0);
        scan.ProbeMac(Microphone, () => [], () => -1);
        Check(scan.Result.GetStatus(Camera) == MediaDeviceDiscoveryStatus.Empty && scan.Result.Diagnostics.Count == 0,
            "An empty list or unknown permission must not be treated as denial.");
        try { scan.Result.GetStatus(Screen); throw new Exception("Screen discovery is separate."); }
        catch (ArgumentOutOfRangeException) { }

        var mic = new MediaDevice("input", "Microphone", Microphone);
        scan.Probe("camera", () => throw new IOException("Wrapped", new EntryPointNotFoundException()), Camera);
        scan.ProbeMac(Microphone, () => [mic], () => 2);
        scan.Probe("output", () => throw new IOException("WASAPI", unchecked((int)0x80070005)), Speaker);
        var result = scan.Result;
        Check(result.GetStatus(Camera) == MediaDeviceDiscoveryStatus.Unavailable &&
            result.GetStatus(Microphone) == MediaDeviceDiscoveryStatus.Partial &&
            result.GetStatus(Speaker) == MediaDeviceDiscoveryStatus.Unavailable &&
            result.Devices.Single() == mic && result.Diagnostics.Select(d => d.Reason).SequenceEqual(
                [MediaDeviceFailure.LibraryMissing, MediaDeviceFailure.AccessDenied, MediaDeviceFailure.AccessDenied]),
            "The scan must preserve other choices and report only the affected groups.");

        scan = new EndpointDiscovery();
        scan.ProbeMac(Camera, () => throw new IOException("No camera list"), () => 1);
        scan.ProbeMac(Microphone, () => throw new IOException("No audio list"), () => 2);
        Check(scan.Result.Diagnostics.Select(d => (d.Kind, d.Backend, d.Reason)).SequenceEqual([
            (Camera, "AVFoundation", MediaDeviceFailure.EnumerationFailed),
            (Camera, "AVFoundation", MediaDeviceFailure.AccessDenied),
            (Microphone, "CoreAudio", MediaDeviceFailure.EnumerationFailed),
            (Speaker, "CoreAudio", MediaDeviceFailure.EnumerationFailed),
            (Microphone, "AVFoundation", MediaDeviceFailure.AccessDenied)]),
            "A failed macOS device list must preserve independent camera and microphone refusals.");
        scan = new EndpointDiscovery();
        scan.ProbeMac(Camera, () => throw new DllNotFoundException(), () => throw new DllNotFoundException());
        scan.ProbeMac(Microphone, () => throw new BadImageFormatException(), () => throw new BadImageFormatException());
        Check(scan.Result.Diagnostics.All(d => d.Reason == MediaDeviceFailure.LibraryMissing) &&
            scan.Result.Diagnostics.Select(d => d.Kind).SequenceEqual([Camera, Microphone, Speaker]),
            "Missing macOS bridges must be reported once per affected kind.");
        Console.WriteLine("PASS: macOS permission failures survive enumeration errors without duplicate bridge diagnostics.");

        scan = new EndpointDiscovery();
        foreach (int resultCode in new[] { -95, -110, -13, -1, -5 })
            scan.ReportV4L2("/dev/video1", resultCode);
        Check(scan.Result.Diagnostics is [
            { Kind: Camera, Backend: "V4L2", Reason: MediaDeviceFailure.TimedOut, Error: TimeoutException },
            { Reason: MediaDeviceFailure.AccessDenied }, { Reason: MediaDeviceFailure.AccessDenied },
            { Reason: MediaDeviceFailure.EnumerationFailed, Error: IOException }],
            "V4L2 must skip unsupported nodes and preserve timeout, denial and I/O failure causes.");
        Console.WriteLine("PASS: V4L2 probe errno classification.");
        CheckV4L2();

        scan = new EndpointDiscovery();
        var speaker = new MediaDevice("output", "Speaker", Speaker);
        scan.Devices.AddRange(LinuxAudioDevices.Select([mic], kinds =>
        {
            Check(kinds.SequenceEqual([Speaker]), "Only an absent direction may be probed.");
            scan.Probe("PulseAudio", () => throw new TimeoutException(), kinds);
            return [];
        }));
        Check(scan.Result.GetStatus(Microphone) == MediaDeviceDiscoveryStatus.Found &&
            scan.Devices.Single().Id == "pw:input" &&
            scan.Result.Diagnostics.Single() is { Kind: Speaker, Reason: MediaDeviceFailure.TimedOut },
            "PulseAudio failure must not invalidate a PipeWire microphone.");
        scan = new EndpointDiscovery();
        scan.Probe("PipeWire", () => throw new IOException("Server failed"), Microphone, Speaker);
        scan.Devices.AddRange(LinuxAudioDevices.Select([], _ => [mic, speaker]));
        Check(scan.Result.GetStatus(Speaker) == MediaDeviceDiscoveryStatus.Partial &&
            scan.Devices.Select(d => d.Id).SequenceEqual(["pulse:input", "pulse:output"]) &&
            scan.Result.Diagnostics.Count == 2 && scan.Result.Diagnostics.All(d => d.Reason == MediaDeviceFailure.EnumerationFailed),
            "Fallback choices must coexist with provider failures of unknown cause.");
        Console.WriteLine("PASS: empty, denied, missing, partial and independent audio fallback.");
    }

    private static void CheckV4L2()
    {
        int scans = 0;
        IEnumerable<string> Paths()
        {
            scans++;
            foreach (string path in new[] { "/dev/video2", "/dev/video", "/dev/video10", "/dev/video1", "/dev/video０",
                "/dev/video0", "/dev/video2/../video1", "/dev/video0x", "/tmp/video3" })
                yield return path;
        }
        var calls = new List<string>();
        int Capture(string path, byte[] card, int capacity)
        {
            calls.Add("in " + path);
            if (path == "/dev/video0") return -95;
            if (path == "/dev/video1") return -13;
            if (path == "/dev/video10") "  カメラ \0ignored"u8.CopyTo(card);
            return capacity == 33 ? 0 : -22;
        }
        int Output(string path, byte[] card, int capacity)
        {
            calls.Add("out " + path);
            if (path == "/dev/video1") return -5;
            "  Loopback  \0"u8.CopyTo(card);
            return capacity == 33 ? 0 : -22;
        }
        var devices = new V4L2Devices(Paths, Capture, Output);
        var scan = new EndpointDiscovery();
        devices.Discover(scan, includeOutputs: true);
        Check(scans == 1 && calls.SequenceEqual([
            "in /dev/video0", "in /dev/video1", "in /dev/video10", "in /dev/video2",
            "out /dev/video0", "out /dev/video1", "out /dev/video10", "out /dev/video2"]),
            "Both probes must share a single, ordinally sorted snapshot of /dev/videoN paths.");
        Check(scan.Devices.SequenceEqual([
            new("v4l2:/dev/video10", "カメラ", Camera), new("v4l2:/dev/video2", "/dev/video2", Camera),
            new("/dev/video0", "Loopback", MediaDeviceKind.VirtualCamera),
            new("/dev/video10", "Loopback", MediaDeviceKind.VirtualCamera),
            new("/dev/video2", "Loopback", MediaDeviceKind.VirtualCamera)]) &&
            scan.Result.GetStatus(Camera) == MediaDeviceDiscoveryStatus.Partial &&
            scan.Result.Diagnostics is [{ Kind: Camera, Reason: MediaDeviceFailure.AccessDenied } denial] &&
            denial.Message.Contains("/dev/video1") && denial.Message.Contains("errno 13"),
            "A failed node must leave other choices, labels and capture diagnostics intact.");
        Check(devices.ListCameras().Select(d => d.Id).SequenceEqual(["/dev/video10", "/dev/video2"]) &&
            devices.ListOutputs().SequenceEqual(scan.Devices.Skip(2)),
            "The standalone V4L2 lists use raw device paths.");

        static int Missing(string path, byte[] card, int capacity) => throw new EntryPointNotFoundException();
        foreach (bool missingCapture in new[] { true, false })
        {
            scan = new EndpointDiscovery();
            var mic = new MediaDevice("pw:mic", "Microphone", Microphone);
            scan.Devices.Add(mic);
            var partial = new V4L2Devices(() => ["/dev/video10"], missingCapture ? Missing : Capture,
                missingCapture ? Output : Missing);
            partial.Discover(scan, includeOutputs: true);
            Check(scan.Devices.Count == 2 && scan.Devices[0] == mic &&
                scan.Devices[1].Kind == (missingCapture ? MediaDeviceKind.VirtualCamera : Camera) &&
                scan.Result.Diagnostics.Single() is { Reason: MediaDeviceFailure.LibraryMissing } failure &&
                failure.Kind == (missingCapture ? Camera : MediaDeviceKind.VirtualCamera),
                "A missing probe export must affect only its own direction.");
        }
        scan = new EndpointDiscovery();
        new V4L2Devices(() => ["/dev/video10"], Capture, Missing).Discover(scan, includeOutputs: false);
        Check(scan.Devices is [{ Kind: Camera }] && scan.Result.Diagnostics.Count == 0,
            "DiscoverEndpoints must not probe loopback outputs.");
        scan = new EndpointDiscovery();
        new V4L2Devices(() => ["/dev/video"], Missing, Missing).Discover(scan, includeOutputs: true);
        Check(scan.Devices.Count == 0 && scan.Result.Diagnostics.Count == 0, "An empty scan must not load hkv4l2.");
        scan = new EndpointDiscovery();
        new V4L2Devices(() => throw new IOException("Cannot scan /dev"), Missing, Missing).Discover(scan, includeOutputs: true);
        Check(scan.Result.Diagnostics is [{ Kind: Camera, Reason: MediaDeviceFailure.EnumerationFailed }],
            "An unreadable directory must end only the V4L2 scan without probing any nodes.");
        Console.WriteLine("PASS: V4L2 path filtering, capture and loopback ordering, labels and isolated probe failures.");
    }

    internal static void Unavailable()
    {
        // Isolated process. Fail the real SDK imports before talking to a service or a camera.
        NativeLibrary.SetDllImportResolver(typeof(MediaDevices).Assembly, (name, _, _) => name switch
        {
            "ole32.dll" or "hkmacaudio" or "libpulse.so.0" => throw new UnauthorizedAccessException(name),
            "hkmaccapture" or "hkaudio" or "hkv4l2" => throw new DllNotFoundException(name),
            _ => 0
        });
        var result = MediaDevices.DiscoverEndpoints();
        Check(result.Devices.Count == 0, "Unexpected choices with imports blocked.");
        foreach (var kind in new[] { Microphone, Speaker })
        {
            Check(result.GetStatus(kind) == MediaDeviceDiscoveryStatus.Unavailable &&
                result.Diagnostics.Any(d => d.Kind == kind && d.Reason == MediaDeviceFailure.AccessDenied),
                $"Missing {kind} denial.");
#if !WINDOWS
            if (OperatingSystem.IsLinux())
                Check(result.Diagnostics.Any(d => d.Kind == kind && d.Backend == "PipeWire" &&
                    d.Reason == MediaDeviceFailure.LibraryMissing), "Missing PipeWire failure.");
#endif
        }
#if WINDOWS
        Check(result.Diagnostics.Any(d => d.Kind == Camera && d.Reason == MediaDeviceFailure.AccessDenied),
            "Media Foundation startup failure was lost.");
        Check(MediaDevices.ListDevices().All(d => d.Kind == Screen),
            "Blocked endpoint imports must leave only synchronous screens.");
#else
        if (OperatingSystem.IsMacOS())
        {
            Check(result.Diagnostics.Single(d => d.Kind == Camera).Reason == MediaDeviceFailure.LibraryMissing,
                "Expected one missing macOS capture bridge diagnostic.");
            Check(MediaDevices.ListDevices().All(d => d.Kind == Screen),
                "A failed macOS audio import must not abort the synchronous list.");
        }
#endif
        Console.WriteLine("PASS: SDK discovery reports blocked imports by device kind.");
    }

    internal static void Snapshot(MediaDeviceDiscoveryResult result)
    {
        Check(result.Devices.All(d => d.Kind is Camera or Microphone or Speaker &&
            !string.IsNullOrWhiteSpace(d.Id) && !string.IsNullOrWhiteSpace(d.Name)) &&
            result.Devices.DistinctBy(d => (d.Kind, d.Id)).Count() == result.Devices.Count,
            "Expected unique camera, microphone and speaker choices.");
        foreach (var kind in new[] { Camera, Microphone, Speaker })
            Console.WriteLine($"{kind}: {result.GetStatus(kind)} ({result.Devices.Count(d => d.Kind == kind)})");
        foreach (var diagnostic in result.Diagnostics)
            Console.WriteLine($"{diagnostic.Kind}: {diagnostic.Backend} / {diagnostic.Reason}");
    }
}
