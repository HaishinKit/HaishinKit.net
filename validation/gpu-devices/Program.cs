using HaishinKit.Mixer.Graphics;
#if !WINDOWS
using HaishinKit.Codecs;
using HaishinKit.Codecs.Linux;
using HaishinKit.Streaming;
using HaishinKit.Mixer.Video;
using System.Runtime.InteropServices;
#endif

// Run once per device index and once with --default in fresh processes.
static void Check(bool result, string detail)
{
    if (!result) throw new InvalidOperationException(detail);
}

var devices = GpuVideoDevices.Enumerate();
for (int i = 0; i < devices.Count; i++)
    Console.WriteLine($"[{i}] {devices[i].Name} ({devices[i].Id})");
Check(devices.All(d => !string.IsNullOrEmpty(d.Id) && !string.IsNullOrEmpty(d.Name)), "Empty device field.");
Check(devices.Select(d => d.Id).Distinct().Count() == devices.Count, "Duplicate device ID.");
Check(!GpuVideoDevices.TrySelect("missing:id") && GpuVideoDevices.SelectedId == null, "Missing device accepted.");
if (devices.Count == 0)
{
    Check(args.Length == 0, "This check requires an available GPU.");
    Console.WriteLine("SKIP device binding (no GPU or bridge)");
    return;
}

bool automatic = args is ["--default"];
var candidate = devices[automatic || args.Length == 0 ? 0 : int.Parse(args[0])];
Check(GpuVideoDevices.TrySelect(candidate.Id), "Enumeration froze selection.");
Check(!GpuVideoDevices.TrySelect("missing:id") && GpuVideoDevices.SelectedId == candidate.Id, "Invalid ID changed selection.");
Check(GpuVideoDevices.TrySelect("") && GpuVideoDevices.SelectedId == null, "Reset before first use failed.");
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
Check(!GpuVideoDevices.TrySelect(automatic ? candidate.Id : null), "Changed bound device.");
Check(GpuVideoDevices.TrySelect(id) && GpuVideoDevices.SelectedId == id, "Idempotent selection failed.");
Console.WriteLine("PASS GPU device selection");
