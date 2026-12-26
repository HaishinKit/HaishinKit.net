using HaishinKit.Mixer.Graphics;
using HaishinKit.Codecs;
using HaishinKit.Streaming;
#if !WINDOWS
using HaishinKit.Codecs.Linux;
using HaishinKit.Mixer.Video;
using System.Runtime.InteropServices;
#endif

// Run each device index, --default and each probe mode in a fresh process.
static void Check(bool result, string detail)
{
    if (!result) throw new InvalidOperationException(detail);
}

static void CheckBound(string? id, string? alternative)
{
    Check(!GpuVideoDevices.TrySelect(alternative, out var failure) &&
        failure is { Stage: GpuVideoStage.Selection, Reason: GpuVideoFailure.SelectionLocked } && failure.DeviceId == alternative &&
        GpuVideoDevices.SelectedId == id, "Changed bound device or lost the reason.");
    Check(GpuVideoDevices.TrySelect(id, out failure) && failure == null, "Idempotent selection failed.");
}

// Declaring explicit encoders must leave the process-wide preference open until first use.
foreach (var (backend, format) in CodecCapabilities.HardwareEncoders)
    _ = CodecCapabilities.CreateHardwareRegistry(backend, format);
foreach (var (backend, format) in CodecCapabilities.HlgEncoders)
{
    using var output = new HlgVideoOutput(16, 16, format, VideoCompositorMode.Cpu, backend);
}
Check(!GpuVideoDevices.TrySelect("missing:id", out var initial) && initial is { Reason: not GpuVideoFailure.SelectionLocked }
    && GpuVideoDevices.SelectedId == null, "Encoder registration locked the GPU or accepted a missing device.");
var devices = GpuVideoDevices.Enumerate(out var enumeration);
if (args is ["--missing-bridge"])
{
    Check(OperatingSystem.IsMacOS() && devices.Count == 0 &&
        enumeration is { Stage: GpuVideoStage.Enumeration, Reason: GpuVideoFailure.LibraryMissing, Error: not null },
        "Run on macOS without libhkvt.");
    var caps = GpuVideoCapabilities.Probe(160, 96, out var errors);
    Check(caps.Storage == null && errors is
        [{ Stage: GpuVideoStage.Initialization, Reason: GpuVideoFailure.LibraryMissing, Error: not null }],
        "Missing Metal bridge was not reported at initialization.");
    Check(GpuVideoDevices.Enumerate().Count == 0 && GpuVideoCapabilities.Probe(160, 96).Storage == null,
        "Legacy calls did not fall back.");
    CheckBound(null, "missing:id");
    Console.WriteLine("PASS missing Metal bridge diagnostics");
    return;
}

#if !WINDOWS
if (args is ["--invalid-node"])
{
    Check(OperatingSystem.IsLinux(), "This check requires Linux.");
    Environment.SetEnvironmentVariable("HAISHINKIT_VAAPI_DEVICE", "/invalid");
    var caps = GpuVideoDevices.SelectAndProbe(null, 160, 96, out var errors);
    Check(caps.Storage == null && errors is
        [{ Stage: GpuVideoStage.Initialization, Reason: GpuVideoFailure.Unsupported, Error: NotSupportedException }] &&
        errors[0].Message == VaapiDevice.LastFailure, "Lost VA-API configuration error.");
    CheckBound(null, "missing:id");
    Console.WriteLine("PASS invalid VA-API render node diagnostics");
    return;
}
#endif

for (int i = 0; i < devices.Count; i++)
    Console.WriteLine($"[{i}] {devices[i].Name} ({devices[i].Id})");
Check(devices.All(d => !string.IsNullOrEmpty(d.Id) && !string.IsNullOrEmpty(d.Name)), "Empty device field.");
Check(devices.Select(d => d.Id).Distinct().Count() == devices.Count, "Duplicate device ID.");
if (devices.Count == 0)
{
    Check(enumeration is { Stage: GpuVideoStage.Enumeration, Message.Length: > 0 }, "Missing enumeration diagnostic.");
    Check(args.Length == 0, "This check requires an available GPU.");
    Console.WriteLine($"SKIP device binding ({enumeration!.Reason})");
    return;
}
Check(enumeration == null, "Unexpected enumeration failure.");

if (args is ["--codec-first"])
{
#if WINDOWS
    // The legacy NVENC transform must lock the default even when the driver rejects the session.
    var result = CodecCapabilities.ProbeEncoder(VideoStreamCodec.H264AnnexB, new(640, 368, 30, 1200000), "nvenc");
    Console.WriteLine($"NVENC probe: {result.Status}");
#else
    Check(OperatingSystem.IsMacOS(), "This check requires VideoToolbox or Windows NVENC.");
    using var encoder = VideoCodec.CreateEncoder(VideoStreamCodec.H264AnnexB, new(160, 96, 30, 400000),
        factoryIdentifier: "video-toolbox");
#endif
    CheckBound(null, devices[0].Id);
    Console.WriteLine("PASS codec locked the preference before the first surface probe");
    return;
}

if (args is ["--race"])
{
    using var start = new Barrier(2);
    bool Attempt(string? requested)
    {
        start.SignalAndWait();
        var caps = GpuVideoDevices.SelectAndProbe(requested, 160, 96, out var errors);
        if (errors is [{ Reason: GpuVideoFailure.SelectionLocked }])
        {
            Check(caps.Storage == null && errors[0].DeviceId == requested, "The losing call probed the wrong device.");
            return false;
        }
        Check(caps.Storage != null, "The winning device could not initialize.");
        return true;
    }
    var explicitRequest = Task.Run(() => Attempt(devices[0].Id));
    bool defaultWon = Attempt(null);
    Check(defaultWon != explicitRequest.GetAwaiter().GetResult(), "Concurrent startup accepted conflicting preferences.");
    CheckBound(defaultWon ? null : devices[0].Id, defaultWon ? devices[0].Id : null);
    Console.WriteLine("PASS competing automatic and explicit selections");
    return;
}

bool automatic = args is ["--default"];
var candidate = devices[args switch
{
    [] or ["--default"] or ["--select-and-probe"] => 0,
    ["--select-and-probe", var index] => int.Parse(index),
    [var index] => int.Parse(index),
    _ => throw new ArgumentException("Expected a device index, --default or --select-and-probe [index].")
}];
Check(GpuVideoDevices.TrySelect(candidate.Id, out var selection) && selection == null, "Enumeration froze selection.");
Check(GpuVideoDevices.SelectAndProbe(null, 161, 96, out var invalid).Storage == null &&
    invalid is [{ Stage: GpuVideoStage.Initialization, Reason: GpuVideoFailure.InvalidCanvas }] &&
    GpuVideoDevices.SelectedId == candidate.Id,
    "Invalid canvas changed selection.");
Check(GpuVideoCapabilities.Probe(160, 0, out invalid).Storage == null &&
    invalid is [{ Reason: GpuVideoFailure.InvalidCanvas }] && invalid[0].DeviceId == candidate.Id,
    "Canvas validation lost the current preference.");
Check(GpuVideoDevices.SelectAndProbe("missing:id", 160, 96, out var missing).Storage == null &&
    missing is [{ Stage: GpuVideoStage.Selection, Reason: GpuVideoFailure.DeviceNotFound, DeviceId: "missing:id" }] &&
    GpuVideoDevices.SelectedId == candidate.Id, "Unknown ID probed the previous device.");
Check(GpuVideoDevices.TrySelect("") && GpuVideoDevices.SelectedId == null, "Reset before first use failed.");
if (args is ["--select-and-probe", ..])
{
    var caps = GpuVideoDevices.SelectAndProbe(candidate.Id, 160, 96, out var diagnostics);
    Check(caps.Storage != null && GpuVideoDevices.SelectedId == candidate.Id, "Could not initialize the selected GPU.");
    Check(diagnostics.All(d => (d.Stage is GpuVideoStage.Composition or GpuVideoStage.MaskedComposition) &&
        d.Message.Length > 0 && d.DeviceId == candidate.Id) &&
        (caps.SupportsMasks ? !diagnostics.Any(d => d.Stage == GpuVideoStage.MaskedComposition) : diagnostics.Count != 0),
        "Inconsistent composition diagnostics.");
    CheckBound(candidate.Id, null);
    Console.WriteLine($"PASS select and probe {caps.Storage}, {caps.MaximumLayers} layers, masks={caps.SupportsMasks}");
    return;
}
string? id = automatic ? null : candidate.Id;
Check(GpuVideoDevices.TrySelect(id), "Selection failed.");
#if CHECK_VULKAN
using (var vulkan = new VulkanVideoCompositor())
{
    // Run Vulkan first so a later surface initialization cannot hide a missing bind.
    Check(!GpuVideoDevices.TrySelect(automatic ? candidate.Id : null), "Vulkan did not freeze selection.");
    var output = new byte[160 * 96 * 3 / 2];
    vulkan.Compose(160, 96, [], output);
    Check(output[160 * 96] == 128, "Unexpected Vulkan output.");
    Console.WriteLine($"Vulkan compute device {vulkan.DeviceName}");
}
#endif
#if WINDOWS
using var dxgi = new DxgiVideoDevice();
Console.WriteLine($"D3D11 LUID {dxgi.AdapterLuid:x16}");
#else
if (OperatingSystem.IsMacOS())
{
    [DllImport("hkvt", EntryPoint = "hk_vt_surface_device_id")]
    static extern ulong SurfaceDevice([Out] byte[] path, int capacity);

    Check(AppleVideoFrame.IsSupported, "Metal initialization failed.");
    byte[] path = new byte[512];
    ulong actual = SurfaceDevice(path, path.Length);
    string device = "metal:" + System.Text.Encoding.UTF8.GetString(path, 0, Array.IndexOf(path, (byte)0));
    Check(actual != 0 && (automatic || device == id), "Wrong Metal command queue.");
    var data = new byte[160 * 96 * 3 / 2];
    Array.Fill(data, (byte)128);
    using var source = AppleVideoFrame.Upload(160, 96, VideoLayerFormat.Nv12Bt601, data);
    using var result = AppleVideoFrame.Compose(160, 96, [new(source, 0, 0, 160, 96, 128)]);
    Check(result.TryCopyTo(data) && data[0] is > 16 and < 128, "Unexpected Metal output.");
    Console.WriteLine($"Metal registryID {actual:x16}");

    foreach (var codec in new[] { VideoStreamCodec.H264AnnexB, VideoStreamCodec.HevcAnnexB })
    {
        int received = 0;
        using var decoder = VideoCodec.CreateDecoder(codec, (frame, _, _) =>
        {
            Check(frame.Width == 160 && frame.Height == 96, "Unexpected VideoToolbox output.");
            received++;
        }, factoryIdentifier: "video-toolbox");
        using var encoder = VideoCodec.CreateEncoder(codec, new(160, 96, 30, 400000), factoryIdentifier: "video-toolbox");
        var packet = encoder.Encode(data, 0, 333333).Single();
        decoder.Push(packet.Data, TimeSpan.Zero);
        decoder.Drain();
        Check(received == 1, $"No VideoToolbox output for {codec}.");
        Console.WriteLine($"VideoToolbox {codec} round trip");
    }
}
else if (OperatingSystem.IsLinux())
{
    string? configured = Environment.GetEnvironmentVariable("HAISHINKIT_VAAPI_DEVICE");
    string expected = string.IsNullOrEmpty(configured) ? VaapiDevice.DefaultRenderNode : configured;
    string node = VaapiDevice.RenderNode;
    Check(automatic ? node == expected : candidate.Name.Contains(Path.GetFileName(node)), "Wrong render node.");
    Console.WriteLine($"VA-API render node {node}");
}
#endif
CheckBound(id, automatic ? candidate.Id : null);
Console.WriteLine("PASS GPU device selection");
