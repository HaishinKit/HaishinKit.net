using System.Runtime.InteropServices;
using System.Reflection;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Mixer.Screens;
using HaishinKit.Mixer.Video;
using HlgValidation;

static ScreenFrame Frame(int width, int height, int y, int u = 512, int v = 512)
{
    ushort[] words = new ushort[width * height * 3 / 2];
    Array.Fill(words, (ushort)(y << 6), 0, width * height);
    for (int i = width * height; i < words.Length; i += 2) { words[i] = (ushort)(u << 6); words[i+1] = (ushort)(v << 6); }
    return new ScreenFrame(MemoryMarshal.AsBytes(words.AsSpan()).ToArray(), width, height) { Format = VideoLayerFormat.P010HlgBt2020 };
}
static void Require(bool condition, string message) { if (!condition) throw new Exception(message); }
static void Reject(Action action) { try { action(); } catch (ArgumentException) { return; } catch (OverflowException) { return; } throw new Exception("Invalid frame accepted"); }

foreach (var (w,h) in new[] { (2,2), (16,10), (640,360) })
foreach (int y in new[] { 64, 128, 512, 720, 940 })
foreach (var (u,v) in new[] { (512,512), (200,800), (900,100) })
{
    var frame = Frame(w,h,y,u,v);
    var before = frame.Pixels.ToArray();
    var actual = HlgSdrConverter.Convert(frame);
    Require(actual.Pixels.Span.SequenceEqual(OriginalHlg.Convert(frame, default).Pixels.Span), "Original color mapping changed");
    Require(frame.Pixels.Span.SequenceEqual(before), "Source changed");
    Require(actual.Format == VideoLayerFormat.Nv12Bt601 && actual.Pixels.Length == w*h*3/2, "Output format/length");
    if (u == 512 && v == 512) Require(actual.Pixels.Span[(w*h)..].ToArray().All(x => x == 128), "Neutral chroma changed");
    if (y == 64 && u == 512 && v == 512) Require(actual.Pixels.Span[0] == 16, "Black level changed");
}
var black = Frame(2,2,64);
Reject(() => HlgSdrConverter.Convert(black with { Format = VideoLayerFormat.Nv12Bt601 }));
Reject(() => HlgSdrConverter.Convert(black with { Width = 3 }));
Reject(() => HlgSdrConverter.Convert(black with { Pixels = new byte[11] }));
Reject(() => HlgSdrConverter.Convert(black with { Width = int.MaxValue-1, Height = int.MaxValue-1 }));
Reject(() => HlgSdrConverter.Convert(black with { Alpha = new byte[3] }));
byte[] alpha = [0,64,128,255];
var withAlpha = HlgSdrConverter.Convert(black with { Alpha = alpha });
alpha[0] = 255;
Require(withAlpha.Alpha.Span[0] == 0, "Alpha not copied");
using (var stop = new CancellationTokenSource())
{
    stop.Cancel();
    try { HlgSdrConverter.Convert(black, stop.Token); throw new Exception("No cancellation"); } catch (OperationCanceledException) { }
}
await using (var worker = new HlgSdrConversionWorker(preferGpu: false))
{
    int old = worker.Generation;
    worker.Request(Frame(1920,1080,940), old);
    for (int i = 0; i < 100; i++) worker.Request(Frame(2,2,512), old);
    worker.Reset();
    Require(worker.Generation != old && worker.Request(black, old) is null, "Old generation accepted");
    var newest = Frame(2,2,64);
    ScreenFrame? output = worker.Request(newest, worker.Generation);
    for (int i = 0; i < 500 && output is null; i++) { await Task.Delay(10); output = worker.Request(newest, worker.Generation); }
    Require(output is { Width: 2, Height: 2 } && output.Pixels.Span[0] == 16, "Latest pending result lost or stale generation published");
    Require(worker.LastError is null, "Worker conversion failed");
    Require(!worker.IsUsingGpu && worker.GpuFallbackReason is null, "Forced CPU mode probed Vulkan");
    Reject(() => worker.Request(black with { Pixels = new byte[1] }, worker.Generation));
}
var ending = new HlgSdrConversionWorker(preferGpu: false);
ending.Request(Frame(1920,1080,940), ending.Generation);
await Task.WhenAll(ending.DisposeAsync().AsTask(), ending.DisposeAsync().AsTask());
Require(ending.Request(black, ending.Generation) is null, "Disposed worker accepted input");
Console.WriteLine("PASS: original HLG color output (135 fixtures), source/alpha ownership, validation, cancellation, latest-frame worker, generation reset and concurrent disposal");

static async Task<ScreenFrame> Preview(HlgSdrConversionWorker worker, ScreenFrame frame)
{
    worker.Reset();
    for (int i = 0; i < 1000; ++i)
    {
        if (worker.Request(frame, worker.Generation) is { } result) return result;
        if (worker.LastError is { } error) throw new Exception("Preview conversion failed", error);
        await Task.Delay(10);
    }
    throw new TimeoutException("Preview conversion timed out");
}

await using var preview = new HlgSdrConversionWorker();
int largest = 0;
var random = new Random(177013);
foreach (var (width, height) in new[] { (2,2), (16,10), (854,480), (1920,1080), (6,8) })
{
    var pixels = new byte[width * height * 3];
    var mask = new byte[width * height];
    random.NextBytes(pixels);
    random.NextBytes(mask);
    var source = new ScreenFrame(pixels, width, height, mask) { Format = VideoLayerFormat.P010HlgBt2020 };
    var expected = HlgSdrConverter.Convert(source);
    var actual = await Preview(preview, source);
    Require(actual.Format == VideoLayerFormat.Nv12Bt601 && actual.Width == width && actual.Height == height &&
        actual.Pixels.Length == expected.Pixels.Length, "Invalid preview layout");
    mask[0] ^= 255;
    Require(actual.Alpha.Span.SequenceEqual(expected.Alpha.Span), "Preview alpha not preserved independently");
    for (int i = 0; i < expected.Pixels.Length; ++i)
        largest = Math.Max(largest, Math.Abs(expected.Pixels.Span[i] - actual.Pixels.Span[i]));
    Require(largest <= 2, $"Preview differs by {largest} codes at {width}x{height}");
    if (args.Contains("--expect-vulkan"))
        Require(preview.IsUsingGpu, $"Vulkan unavailable: {preview.GpuFallbackReason}");
    if (args.Contains("--expect-fallback"))
        Require(!preview.IsUsingGpu && preview.GpuFallbackReason != null && largest == 0, "Expected CPU fallback");
}
Console.WriteLine($"PASS: HLG preview, Vulkan={preview.IsUsingGpu}, max code difference={largest}, fallback={preview.GpuFallbackReason}");

// Exercise the playback adapter with real surfaces. Inspect the lazy manager to
// catch accidental host copies even when a GPU handle remains available.
static IDisposable Wrap(GpuVideoFrame image, byte[] alpha, out ScreenFrame frame)
{
    object?[] parameters = [image, new ReadOnlyMemory<byte>(alpha), null];
    var lease = (IDisposable)typeof(GpuPlaybackDecoderFactory)
        .GetMethod("BorrowFrame", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, parameters)!;
    frame = (ScreenFrame)parameters[2]!;
    return lease;
}

static void NoReadback(ScreenFrame frame)
{
    Require(MemoryMarshal.TryGetMemoryManager<byte, System.Buffers.MemoryManager<byte>>(frame.Pixels, out var manager) &&
        manager.GetType().GetField("host", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(manager) == null,
        "Unexpected preview readback");
}

static VideoLayer Layer(ScreenFrame frame) => new VideoLayer(frame.Pixels, frame.Width, frame.Height,
    0, 0, frame.Width, frame.Height) { Format = frame.Format };

static async Task CheckBorrowed(ScreenFrame source, ScreenFrame expected, VideoSurfaceStorage storage)
{
    await using var worker = new HlgSdrConversionWorker();
    ScreenFrame? result = null;
    for (int i = 0; i < 1000; i++)
    {
        result = worker.RequestBorrowed(source, worker.Generation);
        if (result != null) break;
        if (worker.LastError != null) throw worker.LastError;
        await Task.Delay(10);
    }
    if (result == null) throw new TimeoutException("Missing borrowed preview.");
    Require(worker.IsUsingGpu && worker.NativeFallbackReason == null, $"GPU fallback {worker.NativeFallbackReason} {worker.GpuFallbackReason}");
    Require(result.Alpha.Span.SequenceEqual(expected.Alpha.Span), "Borrowed alpha changed");
    var layer = Layer(result);
    using var image = GpuPlaybackDecoderFactory.Retain(layer) ?? throw new Exception("Missing retained image");
    Require(image.Storage == storage && image.Format == VideoLayerFormat.Nv12Bt601, "Wrong retained output");
    Require(GpuPlaybackDecoderFactory.HasNativePreview(layer) == (storage != VideoSurfaceStorage.VulkanBuffer), "Wrong native route");
    if (storage == VideoSurfaceStorage.VulkanBuffer)
    {
        using var canvas = new VideoCompositor(VideoCompositorMode.Vulkan);
        // The preceding layer has a non-word-aligned byte count. Repeated
        // placements must reuse the same GPU pixels even with an alpha mask.
        var overlay = new VideoLayer(new byte[6], 2, 2, 0, 0, 2, 2);
        var masked = layer with { Alpha = result.Alpha, Opacity = 150 };
        using var composed = canvas.TryComposeVulkanFrame(image.Width, image.Height, [overlay, masked, layer]) ??
            throw new Exception("Cannot compose preview on Vulkan");
        var copy = new byte[image.ByteCount];
        Require(composed.TryCopyTo(copy), "Composed readback failed");
        var original = new byte[image.ByteCount];
        Require(image.TryCopyTo(original) && copy.AsSpan().SequenceEqual(original), "Incorrect Vulkan composition");
    }
    NoReadback(result);
    if (!MemoryMarshal.TryGetArray(source.Pixels, out _)) NoReadback(source);
    worker.Reset();
    Require(GpuPlaybackDecoderFactory.Retain(layer) == null, "Output not released after reset");
    if (storage == VideoSurfaceStorage.VulkanBuffer && !MemoryMarshal.TryGetArray(source.Pixels, out _))
    {
        // The retained image owns one reference. Reset must release the worker's
        // other reference even if the receiver never delivers another frame.
        var owner = image.GetType().GetField("Owner", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(image)!;
        var references = owner.GetType().GetField("references", BindingFlags.Instance | BindingFlags.NonPublic)!;
        for (int i = 0; i < 200 && (int)references.GetValue(owner)! != 1; ++i) await Task.Delay(10);
        Require((int)references.GetValue(owner)! == 1, "Reset kept the previous decoder's Vulkan preview alive");
    }
    await worker.DisposeAsync();
    var pixels = new byte[image.ByteCount];
    Require(image.TryCopyTo(pixels), "Retained preview invalid after worker shutdown");
    int error = 0;
    for (int i = 0; i < pixels.Length; i++)
        error = Math.Max(error, Math.Abs(expected.Pixels.Span[i] - pixels[i]));
    Require(error <= 2, $"Borrowed preview differs by {error} codes");
    Console.WriteLine($"PASS: retained {storage} NV12 without intermediate readback, max code difference={error}");
}

if (args.Contains("--expect-vulkan") || args.Contains("--expect-native"))
{
    const int width = 160, height = 96;
    var pixels = new byte[width * height * 3];
    var mask = new byte[width * height];
    random.NextBytes(pixels);
    random.NextBytes(mask);
    var raw = new ScreenFrame(pixels, width, height, mask) { Format = VideoLayerFormat.P010HlgBt2020 };
    var expected = HlgSdrConverter.Convert(raw);
    if (args.Contains("--expect-vulkan"))
    {
        await CheckBorrowed(raw, expected, VideoSurfaceStorage.VulkanBuffer);
        var narrow = Frame(854, 48, 540, 850, 330);
        await CheckBorrowed(narrow, HlgSdrConverter.Convert(narrow), VideoSurfaceStorage.VulkanBuffer);
        using var canvas = VideoCompositor.CreateHlg(VideoCompositorMode.Vulkan);
        using var image = canvas.TryComposeVulkanFrame(width, height, [Layer(raw)]) ?? throw new Exception("Missing Vulkan P010");
        using var lease = Wrap(image, mask, out var source);
        // The HLG compositor can clip out-of-gamut random codes. Compare
        // conversion with the same P010 picture, independently of its lazy view.
        var reference = new byte[image.ByteCount];
        Require(image.TryCopyTo(reference), "Cannot sample the P010 reference");
        await CheckBorrowed(source, HlgSdrConverter.Convert(raw with { Pixels = reference }), VideoSurfaceStorage.VulkanBuffer);
    }
    if (args.Contains("--expect-native"))
    {
#if WINDOWS
        using var device = new DxgiVideoDevice();
        using var image = device.UploadP010(width, height, pixels);
#else
        using var pool = OperatingSystem.IsLinux() ? new DmaBufUploader(width, height, raw.Format) : null;
        using GpuVideoFrame image = pool != null ? pool.Upload(pixels) : AppleVideoFrame.Upload(width, height, raw.Format, pixels);
#endif
        using var lease = Wrap(image, mask, out var source);
        await CheckBorrowed(source, expected, image.Storage);
    }
}

// A valid CPU frame beyond the GPU canvas limit must be retried, then keep using CPU.
var wide = Frame(8194, 2, 720, 200, 800);
var recovered = await Preview(preview, wide);
Require(recovered.Pixels.Span.SequenceEqual(HlgSdrConverter.Convert(wide).Pixels.Span), "Failed GPU frame lost");
var again = await Preview(preview, black);
Require(!preview.IsUsingGpu && preview.GpuFallbackReason != null && again.Pixels.Span[0] == 16, "CPU fallback lost");
