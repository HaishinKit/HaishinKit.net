using System.Runtime.InteropServices;
using HaishinKit;
using HaishinKit.Codecs;
using HaishinKit.Mixer.Devices;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Streaming;

static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

if (args is ["--mac-diagnostics", "missing" or "partial" or "no-free" or "unsupported"])
{
    if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();
    bool unsupported = args[1] == "unsupported";
    const VideoStreamCodec codec = VideoStreamCodec.Av1;
    var decisions = new Decisions();
    var registry = new VideoCodecRegistry { DecoderSelectionProgress = decisions };
    try { using var decoder = registry.CreateDecoder(codec, (_, _, _) => { }); }
    catch (NotSupportedException) { } // No software provider is registered in this process.
    Require(decisions.Items is [{ Backend: null, Failures: [{ Backend: "video-toolbox" }] }],
        "Missing AV1 fallback decision.");
    var failure = decisions.Items[0].Failures[0];
    Require(failure.Reason == (unsupported ? GpuVideoFailure.Unsupported : GpuVideoFailure.LibraryMissing) &&
        (args[1], failure.Error) is ("missing", DllNotFoundException) or ("partial" or "no-free", EntryPointNotFoundException)
            or ("unsupported", NotSupportedException), "Incorrect SDR AV1 failure.");
    Require(CodecCapabilities.ProbeHlgDecoder(codec, "video-toolbox").Status ==
        (unsupported ? CodecProbeStatus.Unsupported : CodecProbeStatus.LibraryMissing), "Incorrect HLG AV1 failure.");
    if (!unsupported)
    {
        var camera = MediaDevices.DiscoverEndpoints().Diagnostics.Where(d => d.Kind == MediaDeviceKind.Camera).ToArray();
        Require(args[1] == "missing"
            ? camera is [{ Reason: MediaDeviceFailure.LibraryMissing, Error: DllNotFoundException }]
            : camera is [{ Reason: MediaDeviceFailure.LibraryMissing, Error: EntryPointNotFoundException },
                { Reason: MediaDeviceFailure.AccessDenied }], "Incorrect camera bridge or authorization diagnostics.");
        if (args[1] == "no-free")
            Require(MediaDevices.TryRefreshScreens() == null, "Missing screen list release must fail synchronous refresh.");
        var refresh = await MediaDevices.RefreshScreensAsync([], [new("mac-screen:window:3", "Bound", MediaDeviceKind.Screen)]);
        const ScreenTargetKind direct = ScreenTargetKind.Desktop | ScreenTargetKind.Display | ScreenTargetKind.Window;
        var screen = refresh.Diagnostics.Single(d => d.Targets == direct);
        Require(refresh.Screens == null && refresh.FailedTargets == (direct | ScreenTargetKind.Picker) &&
            screen.Reason == MediaDeviceFailure.LibraryMissing &&
            (args[1] == "missing" ? screen.Error is DllNotFoundException : screen.Error is EntryPointNotFoundException),
            "Incorrect screen bridge diagnostics or missing check before allocating the screen list.");
    }
    Console.WriteLine($"PASS macOS bridge diagnostics ({args[1]})");
    return;
}

if (args is ["--av1"] or ["--av1-resolver"])
{
    if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();
    var rejected = new DllNotFoundException("The host rejected the AV1 bridge.");
    bool resolver = args[0] == "--av1-resolver";
    if (resolver)
        NativeLibrary.SetDllImportResolver(typeof(AomCodec).Assembly, (name, _, _) =>
            name == "hkvideo_av1" ? throw rejected : 0);
    AomCodec.Register();
    var registry = new VideoCodecRegistry();
    const string provider = "macos-software";
    const VideoStreamCodec codec = VideoStreamCodec.Av1;
    int frames = 0;
    try
    {
        using var decoder = registry.CreateDecoder(codec, (frame, _, _) =>
        {
            Require(frame.Width == 160 && frame.Height == 96, "Unexpected decoded frame dimensions.");
            frames++;
        }, provider);
        Require(!resolver, "The host resolver was bypassed.");
        using var encoder = registry.CreateEncoder(codec, new(160, 96, 30, 400000), provider);
        var sample = encoder.Encode(new byte[160 * 96 * 3 / 2], 0, 333333).Single();
        decoder.Push(sample.Data, TimeSpan.Zero);
        decoder.Drain();
        Require(frames == 1, "Expected a single decoded frame.");
    }
    catch (DllNotFoundException e) when (resolver && ReferenceEquals(e, rejected)) { }
    Console.WriteLine(resolver ? "PASS application AV1 resolver" : "PASS AV1 software round trip");
    return;
}

var assembly = typeof(Program).Assembly;
var missing = Path.Combine(AppContext.BaseDirectory, "hk_missing_probe");
var (name, first, second) = OperatingSystem.IsWindows()
    ? ("kernel32.dll", "GetCurrentProcessId", "GetCurrentThreadId")
    : (OperatingSystem.IsMacOS() ? "/usr/lib/libSystem.B.dylib" : "libc.so.6", "malloc", "free");
string? trace = null;
if (args is [var fixture])
{
    trace = Environment.GetEnvironmentVariable("HK_BRIDGE_TRACE") ??
        throw new ArgumentException("Set HK_BRIDGE_TRACE to a new trace file path.");
    Require(!File.Exists(trace), "Use a fresh trace path.");
    Require(!NativeBridgeProbe.Inspect(name, assembly, static b => b.HasExports("hk_probe_create"),
        legacyName: Path.GetFullPath(fixture)), "A partial ABI incorrectly selected a legacy library.");
    (name, first, second) = (Path.GetFullPath(fixture), "hk_probe_create", "hk_probe_destroy");
}

Require(NativeBridgeProbe.Inspect(missing, assembly, b => !b.IsLoaded && !b.HasExports(first)),
    "A missing library was reported as available.");
Require(NativeBridgeProbe.Inspect(name, assembly, b => b.HasExports(first, second),
    DllImportSearchPath.AssemblyDirectory), "Required exports were not found.");
Require(!NativeBridgeProbe.Inspect(name, assembly, b => b.HasExports(first, "hk_missing_symbol")),
    "A partial ABI passed the required export check.");
Require(NativeBridgeProbe.Inspect(missing, assembly, b => b.HasExports(first), legacyName: name),
    "The legacy library name was ignored.");
var expected = new EntryPointNotFoundException("Host resolver failed.");
try
{
    NativeBridgeProbe.Inspect<bool>(name, assembly, b => b.HasExports(first) ? throw expected : false);
    throw new InvalidOperationException("A probe exception was suppressed.");
}
catch (EntryPointNotFoundException e) when (ReferenceEquals(e, expected)) { }
if (trace != null)
{
    Require(File.ReadAllText(trace) == "+-+-+-+-", "Every successful probe load must be released before returning.");
    Console.WriteLine("PASS balanced loads and unloads on success, missing export, legacy library and exception");
}
Console.WriteLine("PASS missing library, required exports, partial ABI, legacy lookup and exception identity");

sealed class Decisions : IProgress<VideoCodecSelection>
{
    internal readonly List<VideoCodecSelection> Items = [];
    public void Report(VideoCodecSelection value) => Items.Add(value);
}
