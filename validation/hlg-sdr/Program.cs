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

int fixtures = 0;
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
    fixtures++;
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
Console.WriteLine($"PASS: original HLG color output ({fixtures} fixtures), source/alpha ownership, validation, cancellation, latest-frame worker, generation reset and concurrent disposal");

await CheckBorrowedCpu();

static async Task CheckBorrowedCpu()
{
    await using var worker = new HlgSdrConversionWorker(preferGpu: false);
    async Task<ScreenFrame> Next(ScreenFrame input, ScreenFrame? previous, bool borrow = true)
    {
        for (int i = 0; i < 2000; i++)
        {
            var result = borrow ? worker.RequestBorrowed(input, worker.Generation) : worker.Request(input, worker.Generation);
            if (result != null && !ReferenceEquals(result, previous)) return result;
            await Task.Delay(1);
        }
        throw new TimeoutException("CPU preview stalled", worker.LastError);
    }

    // Hold two conversions at their alpha copy, after all NV12 writes. The consumer
    // keeps the black result until both newer conversions have written their pixels.
    using var first = new GatedPlane(new byte[4]);
    byte[] mask = [1, 2, 3, 4];
    using var second = new GatedPlane(mask);
    byte[] darkMask = [8, 7, 6, 5];
    var black = Frame(2, 2, 64) with { Alpha = darkMask };
    var gray = Frame(2, 2, 512) with { Alpha = first.Memory };
    var white = Frame(2, 2, 940) with { Alpha = second.Memory };
    var oldest = await Next(black, null);
    worker.RequestBorrowed(gray, worker.Generation);
    await first.Started;
    for (int i = 0; i < 100; ++i) worker.RequestBorrowed(Frame(2, 2, i + 64), worker.Generation);
    var held = worker.RequestBorrowed(white, worker.Generation);
    first.Release();
    await second.Started;
    Require(ReferenceEquals(held, oldest) && oldest.Pixels.Span[0] == 16 &&
        oldest.Alpha.Span.SequenceEqual(darkMask) && !oldest.Alpha.Equals(black.Alpha), "Overwrote borrowed CPU preview");
    var ready = worker.RequestBorrowed(white, worker.Generation);
    Require(ready != null && ready.Pixels.Span.SequenceEqual(HlgSdrConverter.Convert(gray).Pixels.Span) &&
        ready.Alpha.Span.SequenceEqual(gray.Alpha.Span) && !ready.Alpha.Equals(oldest.Alpha),
        "Overwrote completed CPU preview during conversion");
    second.Release();
    var latest = await Next(white, ready);
    var direct = HlgSdrConverter.Convert(white);
    Require(latest.Pixels.Span.SequenceEqual(direct.Pixels.Span) && !latest.Pixels.Equals(direct.Pixels) &&
        latest.Alpha.Span.SequenceEqual(mask) && !latest.Alpha.Equals(white.Alpha) &&
        !latest.Alpha.Equals(oldest.Alpha) && !latest.Alpha.Equals(ready!.Alpha), "CPU preview or alpha ownership changed");

    Require(worker.Request(white, worker.Generation) == null, "Request exposed borrowed CPU storage");
    var owned = await Next(white, null, borrow: false);
    Require(!owned.Pixels.Equals(latest.Pixels) && !owned.Pixels.Equals(direct.Pixels) &&
        !owned.Alpha.Equals(latest.Alpha) && !owned.Alpha.Equals(direct.Alpha) && !owned.Alpha.Equals(white.Alpha),
        "Owned CPU results share storage");
    var current = await Next(black, owned);
    using var broken = new GatedPlane(new byte[4]);
    broken.Fail();
    worker.RequestBorrowed(white with { Alpha = broken.Memory }, worker.Generation);
    for (int i = 0; i < 2000 && worker.LastError == null; ++i) await Task.Delay(1);
    Require(worker.LastError is InvalidDataException && current.Pixels.Span[0] == 16 &&
        current.Alpha.Span.SequenceEqual(darkMask), "Failed conversion published a result");
    current = await Next(gray, current);
    Require(worker.LastError == null && current.Pixels.Span.SequenceEqual(HlgSdrConverter.Convert(gray).Pixels.Span) &&
        current.Alpha.Span.SequenceEqual(gray.Alpha.Span),
        "CPU conversion did not recover");

    // Switch size and alternate two immutable inputs. Count allocations across the
    // calling thread, conversion worker and parallel bands after warming both buffers.
    var inputs = new[] { Frame(640, 360, 128, 200, 800), Frame(640, 360, 720, 900, 100) };
    var expected = inputs.Select(input => HlgSdrConverter.Convert(input)).ToArray();
    var buffers = new HashSet<ReadOnlyMemory<byte>>();
    foreach (var input in inputs) current = await Next(input, current);
    long before = GC.GetTotalAllocatedBytes(true);
    for (int i = 0; i < 16; i++)
    {
        current = await Next(inputs[i % 2], current);
        buffers.Add(current.Pixels);
        Require(current.Width == 640 && current.Height == 360 && current.Format == VideoLayerFormat.Nv12Bt601 &&
            current.Alpha.IsEmpty && current.Pixels.Span.SequenceEqual(expected[i % 2].Pixels.Span), "Wrong resized preview");
    }
    long allocated = GC.GetTotalAllocatedBytes(true) - before;
    Require(buffers.Count is >= 2 and <= 3 && allocated < current.Pixels.Length,
        $"Borrowed CPU previews used {buffers.Count} buffers and allocated {allocated} bytes");

    // Warm up both alpha planes, then alternate distinct masks and occasional opaque
    // frames. A reused plane must be copied in full and never exposed on opaque output.
    const int width = 1920, height = 1080;
    var opaque = Frame(width, height, 512);
    var expectedPixels = HlgSdrConverter.Convert(opaque).Pixels;
    var masks = new[] { new byte[width * height], new byte[width * height] };
    Array.Fill(masks[0], (byte)19);
    new Random(42).NextBytes(masks[1]);
    var masked = masks.Select(mask => opaque with { Alpha = mask }).ToArray();
    foreach (var input in masked) current = await Next(input, current);
    var maskedPixels = new HashSet<ReadOnlyMemory<byte>>();
    var alphaBuffers = new HashSet<ReadOnlyMemory<byte>>();
    before = GC.GetTotalAllocatedBytes(true);
    for (int i = 0; i < 16; ++i)
    {
        var input = masked[i % 2];
        current = await Next(input, current);
        maskedPixels.Add(current.Pixels);
        alphaBuffers.Add(current.Alpha);
        Require(!current.Alpha.Equals(input.Alpha) && current.Alpha.Span.SequenceEqual(input.Alpha.Span),
            "Borrowed alpha missing, stale or shared with input");
    }
    long maskedBytes = GC.GetTotalAllocatedBytes(true) - before;
    Require(alphaBuffers.Count is >= 2 and <= 3 && maskedBytes < width * height,
        $"Borrowed CPU previews used {alphaBuffers.Count} alpha buffers and allocated {maskedBytes} bytes");
    for (int i = 0; i < 4; ++i)
    {
        current = await Next(opaque, current);
        Require(current.Alpha.IsEmpty, "Opaque preview exposed a previous alpha plane");
        current = await Next(masked[i % 2], current);
        Require(current.Alpha.Span.SequenceEqual(masks[i % 2]), "Alpha missing after opaque preview");
    }

    using var stale = new GatedPlane(masks[0]);
    int old = worker.Generation;
    worker.RequestBorrowed(opaque with { Alpha = stale.Memory }, old);
    await stale.Started;
    worker.Reset();
    Require(worker.RequestBorrowed(black, old) == null, "Stale borrowed request accepted");
    stale.Release();
    var fresh = await Next(masked[1], null);
    Require(!maskedPixels.Contains(fresh.Pixels) && fresh.Pixels.Span.SequenceEqual(expectedPixels.Span) &&
        !alphaBuffers.Contains(fresh.Alpha) && fresh.Alpha.Span.SequenceEqual(masks[1]),
        "Reset retained old CPU buffers or published stale conversion");

    using var ending = new GatedPlane(black.Pixels.ToArray());
    worker.RequestBorrowed(black with { Pixels = ending.Memory }, worker.Generation);
    await ending.Started;
    var disposal = worker.DisposeAsync();
    ending.Release();
    await disposal;
    Require(worker.RequestBorrowed(black, worker.Generation) == null && owned.Pixels.Span.SequenceEqual(direct.Pixels.Span) &&
        owned.Alpha.Span.SequenceEqual(mask), "Disposal accepted input or changed an owned result");
    Console.WriteLine($"PASS: CPU borrow lifetime, ownership, failure, reset and cancellation. 16 previews used {buffers.Count} NV12 buffers and allocated {allocated} bytes.");
    Console.WriteLine($"PASS: 16 masked 1080p CPU previews used {alphaBuffers.Count} alpha buffers and allocated {maskedBytes} bytes.");
}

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

static async Task<ScreenFrame> NextGpu(HlgSdrConversionWorker worker, ScreenFrame source, ScreenFrame? previous = null)
{
    for (int i = 0; i < 5000; ++i)
    {
        var result = worker.RequestBorrowed(source, worker.Generation);
        if (result != null && !ReferenceEquals(result, previous))
        {
            if (!worker.IsUsingGpu || worker.NativeFallbackReason != null)
                throw new Exception($"GPU fallback {worker.NativeFallbackReason} {worker.GpuFallbackReason}");
            NoReadback(result);
            Require(result.Alpha.Span.SequenceEqual(source.Alpha.Span) &&
                (source.Alpha.IsEmpty || !result.Alpha.Equals(source.Alpha)), "Missing, stale or aliased GPU mask");
            return result;
        }
        await Task.Delay(2);
    }
    throw new TimeoutException("Missing borrowed preview.", worker.LastError);
}

static async Task CheckGpuMasks(ScreenFrame source)
{
    await using var worker = new HlgSdrConversionWorker();
    var alternate = source with { Alpha = new byte[source.Alpha.Length] };
    var opaque = source with { Alpha = default };
    var current = await NextGpu(worker, source);
    current = await NextGpu(worker, alternate, current);
    var buffers = new HashSet<ReadOnlyMemory<byte>>();
    long before = GC.GetTotalAllocatedBytes(true);
    for (int i = 0; i < 16; ++i)
    {
        current = await NextGpu(worker, i % 2 == 0 ? source : alternate, current);
        buffers.Add(current.Alpha);
    }
    long allocated = GC.GetTotalAllocatedBytes(true) - before;
    Require(buffers.Count is >= 2 and <= 3 && allocated < 16 * source.Alpha.Length,
        $"Borrowed GPU previews used {buffers.Count} masks and allocated {allocated} bytes");
    current = await NextGpu(worker, opaque, current);
    current = await NextGpu(worker, source, current);

    // Hold the oldest picture while the second finishes and a third is being filled.
    using var middle = new GatedPlane(alternate.Alpha.ToArray());
    using var newest = new GatedPlane(source.Alpha.ToArray());
    var latest = source with { Alpha = newest.Memory };
    worker.RequestBorrowed(source with { Alpha = middle.Memory }, worker.Generation);
    await middle.Started;
    var held = worker.RequestBorrowed(latest, worker.Generation);
    middle.Release();
    await newest.Started;
    Require(ReferenceEquals(current, held) && current.Alpha.Span.SequenceEqual(source.Alpha.Span),
        "Overwrote borrowed GPU mask");
    var ready = worker.RequestBorrowed(latest, worker.Generation)!;
    Require(ready.Alpha.Span.SequenceEqual(alternate.Alpha.Span) && !ready.Alpha.Equals(current.Alpha),
        "Overwrote completed GPU mask");
    newest.Release();
    var result = await NextGpu(worker, latest, ready);
    Require(!result.Alpha.Equals(current.Alpha) && !result.Alpha.Equals(ready.Alpha), "Reused a live GPU mask");

    using var broken = new GatedPlane(new byte[source.Alpha.Length]);
    broken.Fail();
    worker.RequestBorrowed(source with { Alpha = broken.Memory }, worker.Generation);
    for (int i = 0; i < 2000 && worker.LastError == null; ++i) await Task.Delay(1);
    Require(worker.LastError is InvalidDataException && result.Alpha.Span.SequenceEqual(source.Alpha.Span),
        "Failed GPU mask read damaged the borrowed result");
    current = await NextGpu(worker, alternate, result);
    Require(worker.LastError == null, "GPU mask conversion did not recover");

    var small = Frame(2, 2, 512) with { Alpha = new byte[] { 1, 2, 3, 4 } };
    for (int i = 0; i < 2000 && current.Width != small.Width; ++i)
    {
        current = worker.RequestBorrowed(small, worker.Generation)!;
        await Task.Delay(1);
    }
    Require(current.Alpha.Span.SequenceEqual(small.Alpha.Span), "Resized preview kept the GPU mask");
    Require(worker.Request(small, worker.Generation) == null, "Borrowed preview escaped into owned output");
    ScreenFrame? owned = null;
    for (int i = 0; i < 2000 && owned == null; ++i)
    {
        await Task.Delay(1);
        owned = worker.Request(small, worker.Generation);
    }
    Require(owned != null && !owned.Alpha.Equals(current.Alpha) && !owned.Alpha.Equals(small.Alpha),
        "Owned preview shares mask storage");
    current = await NextGpu(worker, alternate, owned);

    using var stale = new GatedPlane(source.Alpha.ToArray());
    worker.RequestBorrowed(source with { Alpha = stale.Memory }, worker.Generation);
    await stale.Started;
    worker.Reset();
    stale.Release();
    var fresh = await NextGpu(worker, source);
    Require(!buffers.Contains(fresh.Alpha) && !fresh.Alpha.Equals(current.Alpha) &&
        !fresh.Alpha.Equals(result.Alpha) && !fresh.Alpha.Equals(ready.Alpha), "Reused GPU mask across reset");
    using var ending = new GatedPlane(source.Alpha.ToArray());
    worker.RequestBorrowed(source with { Alpha = ending.Memory }, worker.Generation);
    await ending.Started;
    var disposal = worker.DisposeAsync();
    ending.Release();
    await disposal;
    Require(GpuPlaybackDecoderFactory.Retain(Layer(fresh)) == null &&
        owned!.Alpha.Span.SequenceEqual(small.Alpha.Span), "Disposal kept the GPU picture or changed an owned mask");
    if (!MemoryMarshal.TryGetArray(source.Pixels, out _)) NoReadback(source);
    Console.WriteLine($"PASS: GPU mask lifetime, failure, reset and disposal. 16 previews used {buffers.Count} masks and allocated {allocated} bytes.");
}

static async Task CheckBorrowed(ScreenFrame source, ScreenFrame expected, VideoSurfaceStorage storage)
{
    await using var worker = new HlgSdrConversionWorker();
    var result = await NextGpu(worker, source);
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
        await CheckGpuMasks(raw);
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
        await CheckGpuMasks(source);
    }
}

// A valid CPU frame beyond the GPU canvas limit must be retried, then keep using CPU.
var wide = Frame(8194, 2, 720, 200, 800);
var recovered = await Preview(preview, wide);
Require(recovered.Pixels.Span.SequenceEqual(HlgSdrConverter.Convert(wide).Pixels.Span), "Failed GPU frame lost");
var again = await Preview(preview, black);
Require(!preview.IsUsingGpu && preview.GpuFallbackReason != null && again.Pixels.Span[0] == 16, "CPU fallback lost");
