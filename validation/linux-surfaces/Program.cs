using System.Net.Sockets;
using System.Runtime.InteropServices;
using HaishinKit.Codecs;
using HaishinKit.Codecs.Linux;
using HaishinKit.Mixer;
using HaishinKit.Mixer.Audio;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Mixer.Video;
using HaishinKit.Streaming;
#if HAISHINKIT_VULKAN
using Silk.NET.Vulkan;
#endif

static void Require(bool value)
{
    if (!value) throw new InvalidDataException("Unexpected DMA-BUF result.");
}

static void Reject<T>(Action action) where T : Exception
{
    try { action(); }
    catch (T) { return; }
    throw new InvalidDataException($"Expected {typeof(T).Name}.");
}

const int width = 320, height = 192;
const int size = width * height;
var l = new DmaBufLayout(width, 180, VideoLayerFormat.Nv12Bt601, size * 3 / 2, 0, 0, width,
    size, width, width, height);
Require(Marshal.SizeOf<DmaBufLayout>() == 48 && l.IsValid);
Require(!(l with { Width = 0 }).IsValid && !(l with { Height = 181 }).IsValid);
Require(!(l with { Width = 322 }).IsValid && !(l with { SurfaceHeight = 178 }).IsValid);
Require(!(l with { Format = VideoLayerFormat.Nv12Bt709 }).IsValid);
Require(!(l with { Size = l.Size - 1 }).IsValid && !(l with { UVOffset = size - 1 }).IsValid);
Require(!(l with { YStride = uint.MaxValue, Size = uint.MaxValue }).IsValid);
Require(!(l with { UVOffset = uint.MaxValue, Size = uint.MaxValue }).IsValid);
var splitNv12 = l with { Size = size, UVOffset = 0 };
var chromaNv12 = new DmaBufObject(size / 2, 9);
Require(!splitNv12.IsValid && splitNv12.IsValidFor(chromaNv12));
Require(!(splitNv12 with { Size = size - 1 }).IsValidFor(chromaNv12));
Require(!splitNv12.IsValidFor(chromaNv12 with { Size = size / 2 - 1 }));
Require(!splitNv12.IsValidFor(default(DmaBufObject)));
Require(!(splitNv12 with { UVStride = width - 1 }).IsValidFor(chromaNv12));
Require(!(splitNv12 with { YStride = width - 1 }).IsValidFor(chromaNv12));
Require(!(splitNv12 with { UVOffset = uint.MaxValue }).IsValidFor(chromaNv12 with { Size = uint.MaxValue }));
Require(!(splitNv12 with { UVStride = uint.MaxValue }).IsValidFor(chromaNv12 with { Size = uint.MaxValue }));
Require(!(splitNv12 with { Format = VideoLayerFormat.Nv12Bt709 }).IsValidFor(chromaNv12));
var p010 = l with { Format = VideoLayerFormat.P010HlgBt2020, Size = size * 3, UVOffset = size * 2,
    YStride = width * 2, UVStride = width * 2 };
Require(p010.IsValid && !(p010 with { UVStride = width * 2 + 1 }).IsValid);
var split = p010 with { UVOffset = 0, Size = size * 2 };
var chroma = new DmaBufObject(size, 7);
Require(!split.IsValid && split.IsValidFor(chroma));
Require(!l.IsValidFor(chroma) && !(split with { Size = size * 2 - 1 }).IsValidFor(chroma));
Require(!split.IsValidFor(chroma with { Size = size - 1 }) && !split.IsValidFor(default(DmaBufObject)));
Require(!(split with { UVOffset = 1 }).IsValidFor(chroma with { Size = size + 1 }));
Require(!(split with { UVStride = uint.MaxValue - 1 }).IsValidFor(chroma with { Size = uint.MaxValue }));
Require((split with { UVOffset = 8 }).IsValidFor(chroma with { Size = size + 8 }));
if (args is ["--ownership-stub", var library])
{
    DmaBufOwnershipCheck.Run(library, l, p010);
    return;
}
#if HAISHINKIT_VULKAN
// Test the import and copy geometry without a Vulkan driver. Visible height
// excludes the allocation's padding, and both offsets are object-relative.
var paddedNv12 = splitNv12 with { Modifier = 5, YOffset = 3, Size = size + 3, UVOffset = 2, UVStride = 386 };
var uv8 = chromaNv12 with { Size = 2 + 386 * height / 2 };
var y8Image = DmaBufImageInfo.Describe(paddedNv12, uv8, 12, chroma: false);
var uv8Image = DmaBufImageInfo.Describe(paddedNv12, uv8, 12, chroma: true);
Require(y8Image.Object == new DmaBufObject(paddedNv12.Size, 5) && y8Image.Format == Format.R8Unorm &&
    y8Image.PlaneCount == 1 && y8Image.Extent is { Width: 320, Height: 192 } &&
    y8Image.First is { Offset: 3, RowPitch: 320 } && y8Image.FirstCopy is { BufferOffset: 12,
        ImageSubresource.AspectMask: ImageAspectFlags.ColorBit, ImageExtent: { Width: 320, Height: 180 } });
Require(uv8Image.Object == uv8 && uv8Image.Format == Format.R8G8Unorm &&
    uv8Image.PlaneCount == 1 && uv8Image.Extent is { Width: 160, Height: 96 } &&
    uv8Image.First is { Offset: 2, RowPitch: 386 } && uv8Image.FirstCopy is { BufferOffset: 12 + 320 * 180,
        ImageSubresource.AspectMask: ImageAspectFlags.ColorBit, ImageExtent: { Width: 160, Height: 90 } });
Reject<NotSupportedException>(() => DmaBufImageInfo.Describe(paddedNv12 with { UVOffset = 1 }, uv8, 0, chroma: true));
Reject<NotSupportedException>(() => DmaBufImageInfo.Describe(paddedNv12 with { UVStride = 385 }, uv8, 0, chroma: true));
var padded = split with { Modifier = 5, YOffset = 32, Size = split.Size + 32, UVOffset = 8, UVStride = 768 };
var paddedUv = chroma with { Size = 8 + 768 * height / 2 };
var yImage = DmaBufImageInfo.Describe(padded, paddedUv, 12, chroma: false);
var uvImage = DmaBufImageInfo.Describe(padded, paddedUv, 12, chroma: true);
Require(yImage.Object == new DmaBufObject(padded.Size, 5) && yImage.Format == Format.R16Unorm &&
    yImage.PlaneCount == 1 && yImage.Extent is { Width: 320, Height: 192 } &&
    yImage.First is { Offset: 32, RowPitch: 640 } && yImage.FirstCopy is { BufferOffset: 12,
        ImageSubresource.AspectMask: ImageAspectFlags.ColorBit, ImageExtent: { Width: 320, Height: 180 } });
Require(uvImage.Object == paddedUv && uvImage.Format == Format.R16G16Unorm &&
    uvImage.PlaneCount == 1 && uvImage.Extent is { Width: 160, Height: 96 } &&
    uvImage.First is { Offset: 8, RowPitch: 768 } && uvImage.FirstCopy is { BufferOffset: 12 + 320 * 180 * 2,
        ImageSubresource.AspectMask: ImageAspectFlags.ColorBit, ImageExtent: { Width: 160, Height: 90 } });
foreach (var shared in new[] { l, p010 })
{
    var image = DmaBufImageInfo.Describe(shared, null, 0, chroma: false);
    Require(image.PlaneCount == 2 && image.Second.Offset == shared.UVOffset &&
        image.FirstCopy.ImageSubresource.AspectMask == ImageAspectFlags.Plane0Bit &&
        image.SecondCopy.ImageSubresource.AspectMask == ImageAspectFlags.Plane1Bit &&
        image.SecondCopy.BufferOffset == shared.YStride * (uint)shared.Height);
}
Reject<NotSupportedException>(() => DmaBufImageInfo.Describe(p010, null, 0, chroma: true));
Reject<NotSupportedException>(() => DmaBufImageInfo.Describe(l, chroma, 0, chroma: false));
Reject<NotSupportedException>(() => DmaBufImageInfo.Describe(split, chroma with { Size = size - 1 }, 0, chroma: true));
Reject<NotSupportedException>(() => DmaBufImageInfo.Describe(padded with { UVOffset = 2 }, paddedUv, 0, chroma: true));
Console.WriteLine("PASS: Vulkan shared and separate NV12/P010 import layouts and copy regions.");
#endif
var device = Environment.GetEnvironmentVariable("HAISHINKIT_VAAPI_DEVICE");
Require(VaapiDevice.RenderNode == (string.IsNullOrEmpty(device) ? "/dev/dri/renderD128" : device));
Require(VaapiDevice.EnumerateRenderNodes().All(path => path.StartsWith("/dev/dri/renderD", StringComparison.Ordinal)));
using (var invalid = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
    Reject<ArgumentException>(() => DmaBufFrame.Receive(invalid));
Reject<ArgumentOutOfRangeException>(() => new DmaBufUploader(width, 111));
Reject<NotSupportedException>(() => new LinuxHardwareVideoEncoderFactory("nvenc").CreateGpu(VideoStreamCodec.Vp9,
    new(width, height, 30, 800000)));
Require(DmaBufVideoCompositor.MaximumLayers == 128);
Require(!DmaBufVideoCompositor.CanCompose(width, height, []));
Require(!DmaBufVideoCompositor.CanCompose(width, height, [default]));
Require(!DmaBufVideoCompositor.IsSupported(width, 111));
Reject<ArgumentException>(() => new DmaBufVideoCompositor(width, 111));
Reject<ArgumentOutOfRangeException>(() => new DmaBufVideoCompositor(width, height, VideoLayerFormat.Nv12Bt709));
Require(!DmaBufVideoCompositor.CanCompose(width, height, [default], VideoLayerFormat.P010HlgBt2020));
if (!OperatingSystem.IsLinux())
{
    Reject<PlatformNotSupportedException>(() => new DmaBufUploader(width, height));
    Reject<PlatformNotSupportedException>(() => new DmaBufVideoCompositor(width, height));
    Require(!DmaBufVideoCompositor.IsSupported(width, height));
    // Missing bridge or failed 10-bit VPP probe: a second frame must be declined
    // before constructing an uploader, without another device initialization.
    using var unavailableVpp = VideoCompositor.CreateHlg();
    var prepare = typeof(VideoCompositor).GetMethod("PrepareLinuxComposition",
        System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
        .CreateDelegate<Func<int, int, bool, GpuVideoDiagnostic?>>(unavailableVpp);
    Reject<PlatformNotSupportedException>(() => prepare(width, height, false));
    var cached = prepare(width, height, false);
    Require(cached is { Stage: GpuVideoStage.Composition, Reason: GpuVideoFailure.Unsupported, Error: PlatformNotSupportedException }
        && ReferenceEquals(cached, prepare(width, height, true)));

    // Exercise the DMA-BUF route on a host where the platform guard fails before any handle access.
    const System.Reflection.BindingFlags hidden = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
    var constructor = typeof(DmaBufFrame).GetConstructors(hidden).Single();
    var empty = Activator.CreateInstance(constructor.GetParameters()[0].ParameterType, true);
    using var dummyFrame = (DmaBufFrame)constructor.Invoke([empty, l, null]);
    var compose = typeof(VideoCompositor).GetMethod("ComposeNativeCore",
        System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.CreateDelegate<ComposeNative>();
    using var nv12 = new VideoCompositor();
    ReadOnlySpan<GpuVideoLayer> scene = [new(dummyFrame, 0, 0, width, height)];
    const VideoSurfaceStorage dma = VideoSurfaceStorage.DmaBuf;
    Require(compose(dma, width, height, scene, out var failure, nv12) == null &&
        failure is { Stage: GpuVideoStage.Composition, Reason: GpuVideoFailure.Unsupported, Error: PlatformNotSupportedException } &&
        failure.DeviceId == GpuVideoDevices.SelectedId);
    Require(compose(dma, width, height, [default], out var invalidScene, nv12) == null &&
        invalidScene is { Reason: GpuVideoFailure.Unsupported, Error: null });
    long before = GC.GetAllocatedBytesForCurrentThread();
    for (int i = 0; i < 1024; i++)
        Require(compose(dma, width, height, scene, out var repeatedFailure, nv12) == null &&
            ReferenceEquals(failure, repeatedFailure));
    Require(GC.GetAllocatedBytesForCurrentThread() == before);
    Require(compose(dma, width / 2, height, scene, out var resizedFailure, nv12) == null &&
        resizedFailure?.Error is PlatformNotSupportedException && !ReferenceEquals(failure?.Error, resizedFailure.Error));
    Require(compose(dma, width, height, scene, out var hlgFailure, unavailableVpp) == null &&
        ReferenceEquals(cached, hlgFailure));
    Console.WriteLine("PASS: cached VPP diagnostics, 0 B / 1024 frames and reset on resize.");

    // A cached, unavailable scaling pool must keep its original diagnostic for subsequent pictures.
    using var scaler = new GpuVideoScaler();
    var scale = typeof(GpuVideoScaler).GetMethod("TryScale", hidden)!;
    object?[] parameters = [dummyFrame, l.Width / 2, l.Height / 2, null];
    Require(scale.Invoke(scaler, parameters) == null);
    var initialFailure = parameters[3];
    parameters[3] = null;
    Require(initialFailure is GpuVideoDiagnostic { Stage: GpuVideoStage.Scaling, Error: PlatformNotSupportedException } &&
        scale.Invoke(scaler, parameters) == null && ReferenceEquals(initialFailure, parameters[3]));
    Console.WriteLine("PASS: failed DMA-BUF scaling pool preserves its initialization diagnostic.");
}
Console.WriteLine("PASS: render node, shared and separate DMA-BUF plane geometry, padding, pitch, truncation, overflow, socket and provider guards");
NvencInputCheck.Routes();
if (args is ["--nvenc-av1" or "--nvenc-inputs"])
{
    NvencInputCheck.Run(av1: args[0] == "--nvenc-av1");
    return;
}
if (args is []) return;
bool requireSplit = args is ["--vpp" or "--p010", "--require-vulkan-split"];
bool requireVulkan = requireSplit || args is ["--vpp" or "--p010", "--require-vulkan"];
bool requireCompute = requireVulkan || args is ["--vpp" or "--p010", "--require-compute"];
bool requireVppScaling = args is ["--p010", "--require-vpp-scaling"];
if (requireCompute || requireVppScaling) args = [args[0]];
if (args is not (["--vaapi"] or ["--vpp"] or ["--color"] or ["--p010"]))
    throw new ArgumentException("Use --nvenc-av1, --nvenc-inputs, --vaapi, --color, --p010 or --vpp on Linux with an export-capable VA-API device.");
if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();

Console.WriteLine($"VA-API node {VaapiDevice.RenderNode}, available nodes {string.Join(", ", VaapiDevice.EnumerateRenderNodes())}");

if (args is ["--p010"])
{
    const VideoLayerFormat format = VideoLayerFormat.P010HlgBt2020;
    static byte[] Solid(int area, int y, int u, int v)
    {
        var bytes = new byte[area * 3];
        var data = MemoryMarshal.Cast<byte, ushort>(bytes.AsSpan());
        data[..area].Fill((ushort)(y << 6));
        for (int i = area; i < data.Length; i += 2)
        {
            data[i] = (ushort)(u << 6);
            data[i + 1] = (ushort)(v << 6);
        }
        return bytes;
    }
    using var fullPool = new DmaBufUploader(width, height, format);
    using var quarterPool = new DmaBufUploader(width / 2, height / 2, format);
    using var fullFrame = fullPool.Upload(Solid(size, 373, 485, 517));
    // Keep the opaque swatch in gamut so a compute-only device can also
    // round-trip its 10-bit values through the display-light compositor.
    using var upperFrame = quarterPool.Upload(Solid(size / 4, 697, 635, 305));
    var lower = new GpuVideoLayer(fullFrame, 0, 0, width, height);
    var overlayLayer = new GpuVideoLayer(upperFrame, 80, 48, width / 2, height / 2);
    Require(GpuVideoCapabilities.CanComposeHlg(width, height, [lower, overlayLayer]));
    Require(!GpuVideoCapabilities.CanCompose(width, height, [lower, overlayLayer]));
    Require(GpuVideoCapabilities.CanComposeHlg(width, height, [overlayLayer]));
    using var mixer = new DmaBufVideoCompositor(width, height, format);
    // A hidden SDR layer would otherwise force the saturated P010 foreground
    // through the mixed-format kernel, or reject it on a VPP-only system.
    var saturated = Solid(size, 697, 653, 305);
    using (var backgroundPool = new DmaBufUploader(width, height))
    using (var background = backgroundPool.Upload(new byte[size * 3 / 2]))
    using (var foreground = fullPool.Upload(saturated))
    using (var covered = mixer.TryCompose([new(background, 0, 0, width, height),
        new(foreground, 0, 0, width, height)]) ?? throw new InvalidDataException("Opaque P010 rejected."))
    {
        foreground.Dispose();
        var resultBytes = new byte[saturated.Length];
        Require(covered.TryCopyTo(resultBytes) && saturated.AsSpan().SequenceEqual(resultBytes));
    }
    if (requireVppScaling && mixer.SupportsCompute)
        throw new NotSupportedException("Use a VPP-only VA-API bridge or device to verify P010 VPP scaling.");
    if (requireCompute && !mixer.SupportsCompute)
        throw new NotSupportedException("Missing P010 OpenCL or Vulkan sharing.");
    foreach (var extended in new[]
    {
        overlayLayer with { Opacity = 128 },
        overlayLayer with { Alpha = new byte[size / 4] }, overlayLayer with { CornerRadius = 4 }
    })
    {
        Require(GpuVideoCapabilities.CanComposeHlg(width, height, [lower, extended]));
        using var composed = mixer.TryCompose([lower, extended]);
        Require((composed != null) == mixer.SupportsCompute);
    }
    // A negative origin clips the source. Verify uncovered pixels are
    // limited-range 10-bit black, including both interleaved chroma samples.
    using (var clipped = mixer.TryCompose([overlayLayer with { X = -2, Y = 0 }]))
    {
        var bytes = new byte[size * 3];
        Require(clipped != null && clipped.TryCopyTo(bytes));
        var codes = MemoryMarshal.Cast<byte, ushort>(bytes.AsSpan());
        Require(codes[0] == 697 << 6 && codes[width / 2 - 2] == 64 << 6 &&
            codes[size + width - 2] == 512 << 6 && codes[size + width - 1] == 512 << 6);
    }
    using (var resized = mixer.TryCompose([lower, overlayLayer with { DrawWidth = 200 }]))
    {
        if (resized == null && (requireVppScaling || mixer.SupportsCompute))
            throw new InvalidDataException("Required P010 scaling failed.");
        if (resized != null)
        {
            var bytes = new byte[size * 3];
            Require(resized.TryCopyTo(bytes));
            var codes = MemoryMarshal.Cast<byte, ushort>(bytes.AsSpan());
            Require(codes[64 * width + 260] == 697 << 6 && codes[64 * width + 280] == 373 << 6);
        }
    }
    if (requireVppScaling)
    {
        // Map 160x96 to 240x144. Clipping 8 columns and 4 rows would
        // cut at fractional source coordinates, forcing scaleForClip.
        const int w = 240, h = 144, dx = 8, dy = 4;
        var gradient = Solid(size / 4, 0, 0, 0);
        var samples = MemoryMarshal.Cast<byte, ushort>(gradient.AsSpan());
        for (int y = 0; y < height / 2; ++y)
        for (int x = 0; x < width / 2; ++x)
        {
            samples[y * width / 2 + x] = (ushort)((201 + 2 * x + 3 * y) << 6);
            if ((y & 1) == 0)
                samples[size / 4 + y / 2 * (width / 2) + x] =
                    (ushort)(((x & 1) == 0 ? 381 + x : 611 - y) << 6);
        }
        using var rampFrame = quarterPool.Upload(gradient);
        var scaled = new GpuVideoLayer(rampFrame, 0, 0, w, h);
        using var full = mixer.TryCompose([lower, scaled]);
        using var crop = mixer.TryCompose([lower, scaled with { X = -dx, Y = -dy }]);
        var reference = new byte[size * 3];
        var shifted = new byte[size * 3];
        Require(full != null && crop != null && full.TryCopyTo(reference) && crop.TryCopyTo(shifted));
        var original = MemoryMarshal.Cast<byte, ushort>(reference.AsSpan());
        var actual = MemoryMarshal.Cast<byte, ushort>(shifted.AsSpan());
        Require(original[width * 120 + 200] > original[width * 20 + 20] + (250 << 6));
        Require(original[size + 200] > original[size + 20] + (80 << 6));
        Require(original[size + 1] > original[size + 48 * width + 1] + (40 << 6));
        for (int plane = 0; plane < 2; ++plane)
        for (int y = 0; y < ((h - dy) >> plane); ++y)
        for (int x = 0; x < w - dx; ++x)
        {
            int dst = plane * size + y * width + x;
            int src = dst + (dy >> plane) * width + dx;
            Require(Math.Abs(original[src] - actual[dst]) <= (3 << 6));
        }
        Console.WriteLine("PASS: VPP-only P010 luma and chroma after scaling and fractional clipping.");
    }
    Require(!GpuVideoCapabilities.CanComposeHlg(width, height, [overlayLayer with { Format = VideoLayerFormat.Nv12Bt601 }]));
    Require(mixer.TryCompose([lower, overlayLayer with { Alpha = new byte[size / 4 - 1] }]) == null);
    if (mixer.SupportsCompute)
    {
        var sdr = new byte[size * 3 / 2];
        var alpha = new byte[size];
        for (int i = 0; i < size; i++)
        {
            sdr[i] = (byte)(32 + i % 172);
            alpha[i] = (byte)(i % 256);
        }
        for (int i = size; i < sdr.Length; i += 2) { sdr[i] = 93; sdr[i + 1] = 158; }
        using var sdrPool = new DmaBufUploader(width, height);
        // At (0,0) radius 2 covers less than half of the pixel. Alpha 1
        // must round down to zero before conversion to HLG display light.
        var white = new byte[sdr.Length];
        white.AsSpan(0, size).Fill(235);
        white.AsSpan(size).Fill(128);
        var faint = new byte[size];
        faint.AsSpan().Fill(1);
        using (var whiteImage = sdrPool.Upload(white))
        using (var rounded = mixer.TryCompose([new(whiteImage, 0, 0, width, height)
            { CornerRadius = 2, Alpha = faint }]) ?? throw new InvalidDataException("Missing rounded HLG output."))
        {
            var codes = new byte[size * 3];
            Require(rounded.TryCopyTo(codes));
            var y = MemoryMarshal.Cast<byte, ushort>(codes.AsSpan());
            Require(y[0] == (64 << 6) && y[size / 2 + width / 2] > (64 << 6));
        }
        using var sdrImage = sdrPool.Upload(sdr);
        var baseLayer = new VideoLayer(Solid(size / 4, 697, 635, 305), width / 2, height / 2, -12, 0,
            width, height, 203) { Format = format, CornerRadius = 21 };
        foreach (var tag in new[] { VideoLayerFormat.Nv12Bt601, VideoLayerFormat.Nv12Bt709, VideoLayerFormat.Nv12SrgbBt601 })
        {
            var top = new VideoLayer(sdr, width, height, 18, -6, 230, 144, 189, alpha)
                { Format = tag, CornerRadius = 26.5 };
            var cpu = new byte[size * 3];
            P010HlgCompositor.Compose(width, height, [baseLayer, top], cpu);
            using var mixed = mixer.TryCompose([new(upperFrame, baseLayer), new(sdrImage, top)]) ??
                throw new InvalidDataException("Shared P010/NV12 composition failed.");
            var bytes = new byte[cpu.Length];
            if (requireVulkan && !mixer.UsedVulkan)
                throw new InvalidDataException("Mixed scene did not use Vulkan DMA-BUF. Use a bridge without OpenCL sharing.");
            Require(mixed.Layout.IsValidFor(mixed.UVObject));
            if (requireSplit && (upperFrame.UVObject == null || mixed.UVObject == null))
                throw new InvalidDataException("Expected two P010 objects on both Vulkan input and output.");
            Require(mixed.TryCopyTo(bytes));
            var wanted = MemoryMarshal.Cast<byte, ushort>(cpu.AsSpan());
            var actual = MemoryMarshal.Cast<byte, ushort>(bytes.AsSpan());
            for (int i = 0; i < wanted.Length; i++)
                Require((actual[i] & 63) == 0 && Math.Abs(wanted[i] - actual[i]) <= (2 << 6));
        }
        // Exercise the encoder worker too. The same slot must change its VA pool
        // layout when an input changes dynamic range without changing size.
        using var destination = new HlgVideoOutput(width, height, VideoStreamCodec.HevcAnnexB,
            VideoCompositorMode.Auto, "vaapi", enableVulkan: mixer.UsedVulkan) { PreferGpuFrames = true };
        using var queue = new MediaSendQueue(width, height);
        using var stop = new CancellationTokenSource();
        var sceneSink = new SceneSink();
        var nv12 = new VideoLayer(sdr, width, height, 0, 0, width, height, 192, alpha);
        var hdr = nv12 with { Pixels = Solid(size, 373, 485, 517), Format = format };
        queue.VideoHlg(TimeSpan.Zero, [baseLayer, nv12]);
        queue.VideoHlg(TimeSpan.FromMilliseconds(33), [baseLayer, hdr]);
        queue.VideoHlg(TimeSpan.FromMilliseconds(66), [baseLayer, nv12]);
        queue.Drain();
        queue.SendHlg(sceneSink, new TaskCompletionSource().Task, new MixerAudioFormat(48000, 2),
            stop, TimeSpan.FromSeconds(5), static _ => { }, destination);
        Require(sceneSink.Submissions == 3);
        if (requireVulkan) Require(destination.Compositor.UsedVulkanDmaBuf);
        Console.WriteLine("PASS: shared P010 scaling, masked SDR and NV12/P010 upload pool changes.");
    }
    using var result = mixer.TryCompose([lower, overlayLayer]) ?? throw new InvalidDataException(VaapiDevice.LastFailure);
    Require(result.Format == format && result.Layout.IsValidFor(result.UVObject));
    var expected = Solid(size, 373, 485, 517);
    var topBytes = Solid(size / 4, 697, 635, 305);
    for (int plane = 0; plane < 2; plane++)
        for (int row = 0; row < (96 >> plane); row++)
            topBytes.AsSpan(plane * size / 2 + row * width, width)
                .CopyTo(expected.AsSpan(plane * size * 2 + ((48 >> plane) + row) * width * 2 + 160));
    var readback = new byte[size * 3];
    Require(result.TryCopyTo(readback) && readback.SequenceEqual(expected));
    CheckTransport(result, expected);
    Console.WriteLine($"PASS: 10-bit P010 composition, import and SCM_RIGHTS with {(result.UVObject.HasValue ? 2 : 1)} object(s).");
    return;
}

if (args is ["--color"])
{
    // x264 QP 10, 320x192 solid Y=154 U=168 V=78, three SPS VUI variants, same PPS and IDR.
    const string rest = "AAAADAIAAABkHihTLAAAAAWjr4EMsiwAAAWWIhADr/ubA+ZZLCtYACXa8ICq0i5SXikwyt4PpxAMuQ0PLnwACepTr3FxEIsVwtgIsAAAdENiArZTJZvGlwQ==";
    int direct = 0;
    foreach (var (vui, y, u, v) in new[] { ("oEBAK", 148, 173, 76), ("4EBAy", 148, 164, 85), ("4EBAK", 143, 168, 83) })
    {
        byte[] packet = Convert.FromBase64String("AAAAAWdkAAys2UFBmm" + vui + rest);
        const VideoStreamCodec avc = VideoStreamCodec.H264AnnexB;
        var at = TimeSpan.FromTicks(1234567);
        int delivered = 0;
        using var playback = new GpuPlaybackDecoderFactory(avc).Create(avc, (frame, pts, _) =>
        {
            Require(++delivered == 1 && pts == at && frame.Width == width && frame.Height == height &&
                frame.Format == VideoLayerFormat.Nv12Bt601);
            using var gpu = GpuPlaybackDecoderFactory.Retain(new(frame.Pixels, width, height, 0, 0, width, height));
            if (gpu is DmaBufFrame) ++direct;
            var bytes = frame.Pixels.Span;
            for (int i = 0; i < bytes.Length; i++)
                Require(Math.Abs(bytes[i] - (i < size ? y : i % 2 == 0 ? u : v)) <= 2);
        });
        playback.Push(packet, at);
        playback.Drain();
        Require(delivered == 1);
        using var strict = new VaapiVideoDecoderFactory().CreateGpu(avc, (_, _, _) =>
            throw new InvalidDataException("Strict decoder accepted non-BT.601 limited NV12."));
        Reject<NotSupportedException>(() => { strict.Push(packet, at); strict.Drain(); });
    }
    Console.WriteLine($"PASS: BT.709 and full-range SDR playback with strict rejection. VPP {direct}/3, host {3 - direct}/3.");
    return;
}

var pixels = new byte[size * 3 / 2];
pixels.AsSpan(0, size).Fill(64);
pixels.AsSpan(size).Fill(128);
using var uploader = new DmaBufUploader(width, height);
using var first = uploader.Upload(pixels);
using var retained = first.Retain();
first.Dispose();
var copy = new byte[pixels.Length];
Require(!retained.TryCopyTo(copy.AsSpan(1)) && retained.TryCopyTo(copy) && copy.SequenceEqual(pixels));
if (args is ["--vpp"])
{
    Require(DmaBufVideoCompositor.IsSupported(width, height));
    using var compositor = new DmaBufVideoCompositor(width, height);
    if (requireCompute && !compositor.SupportsCompute)
        throw new NotSupportedException("Missing NV12 OpenCL or Vulkan sharing.");
    var overlay = new byte[pixels.Length];
    overlay.AsSpan(0, size).Fill(176);
    for (int i = size; i < overlay.Length; i += 2) { overlay[i] = 102; overlay[i + 1] = 152; }
    using var upper = uploader.Upload(overlay);
    var bottom = new GpuVideoLayer(retained, 0, 0, width, height);
    var top = new GpuVideoLayer(upper, 80, 48, 160, 96);
    var capabilities = GpuVideoCapabilities.Probe(width, height);
    Require(capabilities.Storage == VideoSurfaceStorage.DmaBuf && capabilities.MaximumLayers == DmaBufVideoCompositor.MaximumLayers &&
        capabilities.SupportsEncoderRoute(VideoStreamCodec.H264AnnexB, "vaapi") &&
        capabilities.SupportsHlgEncoderRoute(VideoStreamCodec.HevcAnnexB, "vaapi") &&
        capabilities.SupportsHlgEncoderRoute(VideoStreamCodec.Av1, "vaapi") &&
        !capabilities.SupportsHlgEncoderRoute(VideoStreamCodec.HevcAnnexB) &&
        capabilities.SupportsEncoderRoute(VideoStreamCodec.H264AnnexB, "nvenc") &&
        capabilities.SupportsHlgEncoderRoute(VideoStreamCodec.HevcAnnexB, "nvenc") &&
        capabilities.SupportsDecoderRoute(VideoStreamCodec.H264AnnexB) && capabilities.SupportsDecoderRoute(VideoStreamCodec.HevcAnnexB) &&
        capabilities.SupportsDecoderRoute(VideoStreamCodec.HevcAnnexB, "vaapi") &&
        capabilities.SupportsDecoderRoute(VideoStreamCodec.Av1) &&
        capabilities.SupportsDecoderRoute(VideoStreamCodec.Av1, "vaapi") &&
        capabilities.SupportsDecoderRoute(VideoStreamCodec.Av1, "nvdec") &&
        !capabilities.SupportsDecoderRoute(VideoStreamCodec.Vp9, "nvdec"));
    Require(GpuVideoCapabilities.CanCompose(width, height, [bottom, top]));
    using var automatic = new VideoCompositor();
    using var native = automatic.TryComposeGpu(width, height, [bottom, top]);
    Require(native is DmaBufFrame);
    Require(compositor.TryCompose([bottom, top with { X = 7 }]) == null);
    Require(compositor.TryCompose([bottom, top with { Alpha = new byte[size - 1] }]) == null);
    var mask = new byte[size];
    for (int i = 0; i < size; i++) mask[i] = (byte)(i % 256);
    var masked = top with { X = -8, CornerRadius = 24, Alpha = mask, Opacity = 191 };
    Require(DmaBufVideoCompositor.CanCompose(width, height, [bottom, masked]));
    // Keep the rounded-corner compute path active while the same slot loses and regains alpha.
    for (int pass = 0; pass < 3; pass++)
    {
        byte[] plane = pass == 1 ? [] : mask;
        using var composed = compositor.TryCompose([bottom, masked with { Alpha = plane }]);
        Require((composed != null) == compositor.SupportsCompute && capabilities.SupportsMasks == compositor.SupportsCompute);
        if (composed != null)
        {
            var expected = new byte[copy.Length];
            new Nv12Compositor().Compose(width, height,
                [new(pixels, width, height, 0, 0, width, height),
                 new(overlay, width, height, -8, 48, 160, 96, 191, plane) { CornerRadius = 24 }], expected);
            Require(composed.TryCopyTo(copy));
            for (int i = 0; i < copy.Length; i++) Require(Math.Abs(copy[i] - expected[i]) <= 1);
            if (requireVulkan && !compositor.UsedVulkan)
                throw new InvalidDataException("Masked scene did not use Vulkan DMA-BUF. Use a bridge without OpenCL sharing.");
            if (requireSplit && (retained.UVObject == null || upper.UVObject == null || composed.UVObject == null))
                throw new InvalidDataException("Expected two NV12 objects on both Vulkan inputs and output.");
            if (pass < 2) continue;
            if (requireSplit) CheckTransport(composed, copy);
            if (compositor.UsedVulkan)
            {
                using var repeated = retained.Retain();
                // The same VA surface appears twice, with independent per-layer masks.
                using var duplicate = automatic.TryComposeGpu(width, height, [bottom,
                    masked with { Frame = repeated }, masked]);
                Require(duplicate is DmaBufFrame && automatic.UsedVulkanDmaBuf && duplicate.TryCopyTo(copy));
                Require(automatic.TryComposeGpu(width, height, [default]) == null && !automatic.UsedVulkanDmaBuf);
                Console.WriteLine("PASS: Vulkan DMA-BUF composition with repeated input and reusable masks.");
            }
            Console.WriteLine("PASS: shared NV12 rounded corners and per-pixel alpha.");
        }
    }
    Require(!DmaBufVideoCompositor.CanCompose(width, height, [top with { X = int.MinValue }]));
    Require(!DmaBufVideoCompositor.CanCompose(width, height, [top with { Y = int.MaxValue - 1 }]));
    void Scene(GpuVideoLayer[] layers, int left, int right)
    {
        Require(DmaBufVideoCompositor.CanCompose(width, height, layers));
        using var result = compositor.TryCompose(layers) ?? throw new InvalidDataException("VPP rejected clipped scene.");
        Require(result.TryCopyTo(copy));
        Require(Math.Abs(copy[24 * width + 24] - left) <= 2 && Math.Abs(copy[size - 24 * width - 24] - right) <= 2);
    }
    // The exact crop in the source would start at 8/3 px, or 5 px.
    // Pre-scaling before the final crop must preserve the visible extent.
    Scene([bottom, top with { X = -2, Y = 0, DrawWidth = 240 }], 176, 64);
    Scene([bottom, top with { X = -4, Y = 0, DrawWidth = 256 }], 176, 64);
    Scene([bottom, top with { X = 82, Y = 98, DrawWidth = 240, DrawHeight = 100 }], 64, 176);
    // Compare a clipped pattern with the same image scaled without clipping.
    // The visible Y and UV samples must be a slice of that reference, including
    // the two edges. Rounding the crop before scaling moves the stripes.
    for (int y = 0; y < height; y++)
    for (int x = 0; x < width; x += 2)
    {
        bool stripe = (x / 8 + y / 8) % 2 == 0;
        overlay[y * width + x] = overlay[y * width + x + 1] = stripe ? (byte)64 : (byte)176;
        if ((y & 1) != 0) continue;
        int uv = size + y / 2 * width + x;
        overlay[uv] = stripe ? (byte)108 : (byte)148;
        overlay[uv + 1] = stripe ? (byte)150 : (byte)106;
    }
    using var pattern = uploader.Upload(overlay);
    var reference = new byte[copy.Length];
    foreach (var (x, y, w, h) in new[] { (-62, 0, 240, 96), (-60, 0, 256, 96), (142, 98, 240, 100) })
    {
        var scaled = new GpuVideoLayer(pattern, 0, 0, w, h);
        using var full = compositor.TryCompose([bottom, scaled]);
        using var clipped = compositor.TryCompose([bottom, scaled with { X = x, Y = y }]);
        Require(full != null && full.TryCopyTo(reference) && clipped != null && clipped.TryCopyTo(copy));
        for (int row = Math.Max(y, 0); row < Math.Min(y + h, height); row += 2)
        for (int col = Math.Max(x, 0); col < Math.Min(x + w, width); col++)
        {
            int src = (row - y) * width + col - x, dst = row * width + col;
            int srcUv = size + (row - y) / 2 * width + col - x, dstUv = size + row / 2 * width + col;
            Require(Math.Abs(reference[src] - copy[dst]) <= 3 &&
                Math.Abs(reference[src + width] - copy[dst + width]) <= 3 &&
                Math.Abs(reference[srcUv] - copy[dstUv]) <= 3);
        }
    }
    // Preserve the first layer through every intermediate pass. The top
    // rectangle becomes visible only on the final pass.
    foreach (var count in new[] { 16, 17, 32, DmaBufVideoCompositor.MaximumLayers })
    {
        var stack = Enumerable.Repeat(top, count).ToArray();
        stack[0] = bottom;
        stack[^1] = top with { X = 240, Y = 144 };
        Scene(stack, 64, 176);
    }
    var tooMany = Enumerable.Repeat(bottom, DmaBufVideoCompositor.MaximumLayers + 1).ToArray();
    Require(!DmaBufVideoCompositor.CanCompose(width, height, tooMany) && compositor.TryCompose(tooMany) == null);
    Scene([top, bottom], 64, 64);
    Scene([top with { X = -40, Y = -24 }], 176, 16);
    Scene([bottom, top with { X = 240, Y = 144 }], 64, 176);
    Scene([bottom, top with { Y = height }], 64, 64);
    Scene([bottom with { Opacity = 0 }], 16, 16);
    Scene([bottom with { X = -width }], 16, 16);
    Scene([top with { X = width }, bottom], 64, 64);
    Require(compositor.TryCompose([bottom, top with { DrawWidth = int.MaxValue - 1 }]) == null);
    Require(compositor.TryCompose([bottom, top with { Frame = first }]) == null);
    using var mixed = compositor.TryCompose([bottom, top]) ?? throw new NotSupportedException("VA-API composition unavailable.");
    using var half = compositor.TryCompose([bottom, top with { Opacity = 128 }]);
    if (half != null) Scene([top with { X = -40, Y = -24, Opacity = 128 }], 96, 16);
    upper.Dispose();
    compositor.Dispose();
    Reject<ObjectDisposedException>(() => compositor.TryCompose([bottom]));
    Require(mixed.TryCopyTo(copy));
    Require(Math.Abs(copy[0] - 64) <= 2 && Math.Abs(copy[width * 96 + 160] - 176) <= 2 &&
        Math.Abs(copy[size + width * 48 + 160] - 102) <= 2 && Math.Abs(copy[size + width * 48 + 161] - 152) <= 2);
    if (half != null)
        Require(half.TryCopyTo(copy) && Math.Abs(copy[width * 96 + 160] - 120) <= 3);
    Console.WriteLine($"PASS: VA-API VPP placement, scale, NV12, lifetime and rejection. Global alpha: {half != null}");
    return;
}
CheckTransport(retained, pixels);
Console.WriteLine($"PASS: NV12 retain, import and SCM_RIGHTS with {(retained.UVObject.HasValue ? 2 : 1)} object(s).");

var factory = new LinuxHardwareVideoEncoderFactory("vaapi") { PreferDmaBuf = true };
const VideoStreamCodec codec = VideoStreamCodec.H264AnnexB;
const long step = TimeSpan.TicksPerSecond / 30;
int decoded = 0, output = 0;
var settings = new VideoEncoderSettings(width, height, 30, 800000);
using var source = factory.Create(codec, settings);
using var sink = factory.CreateGpu(codec, settings);
var delayed = new Queue<GpuVideoFrame>();
using var decoder = new VaapiVideoDecoderFactory().CreateGpu(codec, (gpu, pts, duration) =>
{
    Require(gpu is DmaBufFrame && gpu.Width == width && gpu.Height == height && duration > TimeSpan.Zero);
    if (delayed.Count == 12) delayed.Dequeue().Dispose();
    delayed.Enqueue(gpu.Retain());
    var target = (IGpuVideoEncoder)sink;
    Require(target.CanEncode(gpu));
    output += target.EncodeGpu(gpu, pts.Ticks, duration.Ticks).Count;
    decoded++;
});
var packets = new List<EncodedSample>();
for (int n = 0; n < 48; n++)
    packets.AddRange(((IGpuVideoEncoder)source).EncodeGpu(retained, n * step, step));
packets.AddRange(source.Drain());
foreach (var sample in packets) decoder.Push(sample.Data, TimeSpan.FromTicks(sample.Timestamp));
decoder.Drain();
output += sink.Drain().Count;
decoder.Dispose();
Require(decoded == 48 && output >= 48 && delayed.Count == 12);
while (delayed.TryDequeue(out var picture))
    using (picture)
        Require(picture.TryCopyTo(copy) && Math.Abs(copy[0] - 64) < 16 && Math.Abs(copy[size] - 128) < 16);
Console.WriteLine("PASS: H.264 VA-API GPU decode and re-encode with decoder pool lifetime preserved");

int pictures = 0;
var automaticPlayback = new VideoCodecRegistry { SdrMaximumRetainedBytes = GpuPlaybackDecoderFactory.DefaultMaximumRetainedBytes };
using var player = automaticPlayback.CreateDecoder(codec, (frame, _, _) =>
{
    using var native = GpuPlaybackDecoderFactory.Retain(new(frame.Pixels, width, height, 0, 0, width, height));
    Require(native is DmaBufFrame);
    pictures++;
});
foreach (var sample in packets) player.Push(sample.Data, TimeSpan.FromTicks(sample.Timestamp));
player.Drain();
Require(pictures == 48);
Console.WriteLine("PASS: H.264 automatic playback on VA-API with DMA-BUF frames");

static void CheckTransport(DmaBufFrame source, byte[] expected)
{
    using var preview = new VideoPreviewOutput();
    Require(preview.SubmitGpuVideo(TimeSpan.Zero, source) == GpuVideoSubmission.Accepted);
    Require(preview.TryTake(out var owned, out var pixels, out var pts) && pixels == null && pts == TimeSpan.Zero);
    using var frame = owned as DmaBufFrame ?? throw new InvalidDataException("Missing DMA-BUF preview.");
    Require(frame.Layout == source.Layout && frame.UVObject == source.UVObject && frame.Layout.IsValidFor(frame.UVObject));
    DmaBufFrame Import()
    {
        using var yFd = frame.Export(0);
        if (frame.UVObject is { } uv)
        {
            Reject<InvalidOperationException>(() => frame.Export());
            using var uvFd = frame.Export(1);
            return DmaBufFrame.Import(frame.Layout, yFd, uv, uvFd);
        }
        Reject<ArgumentOutOfRangeException>(() => frame.Export(1));
        return DmaBufFrame.Import(frame.Layout, yFd);
    }
    // Import must own duplicates after the borrowed descriptors are closed.
    var readback = new byte[expected.Length];
    using var imported = Import();
    Require(imported.Layout == frame.Layout && imported.UVObject == frame.UVObject &&
        imported.TryCopyTo(readback) && readback.SequenceEqual(expected));
    int[] pair = new int[2];
    Require(socketpair(1, 5 | 0x80000, 0, pair) == 0); // AF_UNIX, SOCK_SEQPACKET | SOCK_CLOEXEC
    using var sender = new Socket(new SafeSocketHandle(pair[0], ownsHandle: true));
    using var receiver = new Socket(new SafeSocketHandle(pair[1], ownsHandle: true));
    sender.Send(new byte[] { 0 });
    Reject<IOException>(() => DmaBufFrame.Receive(receiver));
    frame.Send(sender);
    using var received = DmaBufFrame.Receive(receiver);
    Require(received.Layout == frame.Layout && received.UVObject == frame.UVObject &&
        received.TryCopyTo(readback) && readback.SequenceEqual(expected));
}

[DllImport("libc")]
static extern int socketpair(int domain, int type, int protocol, [Out] int[] sockets);

delegate GpuVideoFrame? ComposeNative(VideoSurfaceStorage? storage, int width, int height,
    ReadOnlySpan<GpuVideoLayer> layers, out GpuVideoDiagnostic? diagnostic, VideoCompositor? owner);

sealed class SceneSink : IFormattedMediaMixerOutput, IGpuVideoOutput
{
    public int Submissions { get; private set; }
    byte[]? first;
    public GpuVideoSubmission SubmitGpuVideo(TimeSpan time, GpuVideoFrame frame)
    {
        var bytes = new byte[frame.ByteCount];
        if (frame is not DmaBufFrame || frame.Format != VideoLayerFormat.P010HlgBt2020 || !frame.TryCopyTo(bytes))
            throw new InvalidDataException("Expected a readable P010 DMA-BUF scene.");
        first ??= bytes;
        if (first.AsSpan().SequenceEqual(bytes) != (Submissions != 1))
            throw new InvalidDataException("Stale layer after changing upload format.");
        Submissions++;
        return GpuVideoSubmission.Accepted;
    }

    public void OnVideo(TimeSpan time, ReadOnlySpan<byte> pixels, int width, int height) =>
        throw new InvalidDataException("Unexpected host fallback for a mixed scene.");
    public void OnAudio(TimeSpan time, ReadOnlySpan<short> samples, MixerAudioFormat format) =>
        throw new InvalidDataException("Unexpected audio.");
}
