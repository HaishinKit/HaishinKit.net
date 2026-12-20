using System.Runtime.InteropServices;
using HaishinKit.Codecs;
#if !WINDOWS
using HaishinKit.Codecs.Linux;
#endif
using HaishinKit.Mixer.Graphics;
using HaishinKit.Mixer.Video;
using HaishinKit.Streaming;
using static HaishinKit.Streaming.VideoStreamCodec;

IVideoDecoderFactory[] factories =
[
    new NvdecVideoDecoderFactory(hlg: true),
#if !WINDOWS
    new VaapiVideoDecoderFactory(hlg: true),
#endif
];
bool missing = args is ["--missing"];
if (missing)
    NativeLibrary.SetDllImportResolver(typeof(VideoCodec).Assembly, (name, _, _) =>
        name is "hkvideo_hw" or "hkvaapi" ? throw new DllNotFoundException(name) : 0);

var required = missing ? new HashSet<string>() : args.ToHashSet(StringComparer.Ordinal);
if (required.Remove("--vulkan-gpu"))
{
    CheckVulkan(Pattern(Av1, false), false, true);
    CheckVulkan(Pattern(Av1, true), true, true);
    // Limited black with BT.709 matrix requires host normalization.
    CheckVulkan(Convert.FromBase64String("EgAKDgIAAAVh5/ZjV8yBAQCCMhcQAIgAgMMEEEAAAgCVzm33fHeJXOJ+gA=="), false, false);
}
bool requireGpu = required.Remove("--nvdec-gpu"), forceHost = required.Remove("--nvdec-host");
if (requireGpu || forceHost)
{
    if (requireGpu && forceHost || !required.Any(x => x.StartsWith("nvdec/", StringComparison.Ordinal)))
        throw new ArgumentException("Specify --nvdec-gpu or --nvdec-host with nvdec/H264AnnexB, nvdec/HevcAnnexB or nvdec/Av1.");
#if !WINDOWS
    if (forceHost)
        NativeLibrary.SetDllImportResolver(typeof(VideoCodec).Assembly, (name, _, _) =>
            name == "hkvaapi" ? throw new DllNotFoundException(name) : 0);
#endif
    if (required.Remove("nvdec/H264AnnexB"))
        CheckPlayback(H264AnnexB, Pattern(H264AnnexB, false), false, requireGpu);
}
foreach (var factory in factories)
{
    if (!factory.Codecs.SequenceEqual([HevcAnnexB, Av1]) || factory.IsAvailable(H264AnnexB) ||
        factory.IsAvailable(Vp9) || !factory.Identifier.EndsWith("-hlg", StringComparison.Ordinal))
        throw new InvalidOperationException("Unexpected HLG decoder declaration.");
    RejectOpen(factory, H264AnnexB);
    Console.WriteLine($"PASS {factory.Identifier} format guards");
    foreach (var codec in factory.Codecs)
    {
        var route = $"{factory.Identifier[..^4]}/{codec}";
        if (missing)
        {
            if (factory.IsAvailable(codec)) throw new Exception($"Missing bridge available on {route}.");
            RejectOpen(factory, codec);
            Console.WriteLine($"PASS {route} missing bridge rejected");
            continue;
        }
        if (!required.Remove(route)) continue;
        if (!factory.IsAvailable(codec)) throw new Exception($"Required HLG decoder unavailable: {route}.");

        // Black 320x180 single-frame x265 and SVT-AV1 Main10 streams, limited-range
        // BT.2020. Send the picture directly, without an encoder or a network session.
        var hlg = Convert.FromBase64String(codec == HevcAnnexB
            ? "AAAAAUABDAH//wIgAAADAJAAAAMAAAMAPJWUCQAAAAFCAQECIAAAAwCQAAADAAADADygCggMHztllZUpMLwFqEiQSCAAAAMAIAAAAwPBAAAAAUQBwHPBiQAAAU4BkwESgAAAASgBrCExJVVSDn/+6/NFZnnTDBUdv5zK0xS+cyYWkBh1lAD8gBpUAAaMAAADACCg"
            : "EgAKDgIAAAUh5/ZiV8qEiQSCMhgQAItAgccMMEAAAAMk/8aHiGcam1P3LjQ=");
        if ((requireGpu || forceHost) && factory is NvdecVideoDecoderFactory)
        {
            CheckPlayback(codec, Pattern(codec, true), true, requireGpu);
            CheckPlayback(codec, Pattern(codec, false), false, requireGpu);
        }
        var pq = Convert.FromBase64String(codec == HevcAnnexB
            ? "AAAAAUABDAH//wIgAAADAJAAAAMAAAMAPJWUCQAAAAFCAQECIAAAAwCQAAADAAADADygCggMHztllZUpMLwFqEiASCAAAAMAIAAAAwPBAAAAAUQBwHPBiQAAASgBrCExJVVSDn/+6/NFZnnTDBUdv5zK0xS+cyYWkBh1lAD8gBpUAAaMAAADACCg"
            : "EgAKDgIAAAUh5/ZiV8qEiASCMhgQAItAgccMMEAAAAMk/8aHiGcam1P3LjQ=");
        int frames = 0;
        var timestamp = TimeSpan.FromTicks(10_000_000_123);
        using var decoder = factory.Create(codec, (frame, pts, duration) =>
        {
            const int area = 320 * 180;
            var words = MemoryMarshal.Cast<byte, ushort>(frame.Pixels.Span);
            if (frame.Format != VideoLayerFormat.P010HlgBt2020 || frame.Width != 320 || frame.Height != 180 ||
                frame.Pixels.Length != area * 3 || Math.Abs((words[area - 1] >> 6) - 64) > 16 ||
                Math.Abs((words[area] >> 6) - 512) > 16 || Math.Abs((words[^1] >> 6) - 512) > 16 ||
                pts != timestamp || duration <= TimeSpan.Zero)
                throw new Exception($"Unexpected {route} P010 frame or timestamp.");
            frames++;
        });
        for (int pass = 0; pass < 2; pass++)
        {
            if (pass > 0) decoder.Reset();
            timestamp += TimeSpan.FromSeconds(1);
            decoder.Push(hlg, timestamp);
            decoder.Drain();
            decoder.Drain();
            if (frames != pass + 1) throw new Exception($"Incorrect frame count: {route}.");
        }
        decoder.Reset();
        try
        {
            decoder.Push(pq, timestamp);
            decoder.Drain();
            throw new Exception($"Unexpected PQ acceptance: {route}.");
        }
        catch (Exception error) when (error is InvalidDataException or NotSupportedException) { }
        if (frames != 2) throw new Exception($"PQ frame incorrectly identified as HLG: {route}.");
        Console.WriteLine($"PASS {route} P010, crop, timestamp, reset, drain and PQ rejection");
    }
}
if (required.Count != 0)
    throw new ArgumentException("Expected --missing or explicit routes such as nvdec/HevcAnnexB nvdec/Av1 vaapi/HevcAnnexB vaapi/Av1.");

static void RejectOpen(IVideoDecoderFactory factory, VideoStreamCodec codec)
{
    try { using var unexpected = factory.Create(codec, static (_, _, _) => { }); }
    catch (NotSupportedException) { return; }
    throw new Exception($"Unexpected {factory.Identifier} decoder or fallback for {codec}.");
}

static void CheckPlayback(VideoStreamCodec codec, byte[] packet, bool hlg, bool requireGpu)
{
    const int width = 320, height = 180;
    var format = hlg ? VideoLayerFormat.P010HlgBt2020 : VideoLayerFormat.Nv12Bt601;
#if WINDOWS
    using var device = new DxgiVideoDevice();
    var registry = CodecCapabilities.CreateNvdecPlaybackRegistry(device, codec, hlg, 1);
    if (!requireGpu) device.Dispose(); // The shared D3D11 device is no longer available.
#else
    var registry = hlg ? CodecCapabilities.CreateHlgDecoderRegistry("nvdec", codec, true, 1)
        : CodecCapabilities.CreateHardwareDecoderRegistry("nvdec", codec, 1);
#endif
    int count = 0;
    VideoLayer layer = default;
    void Receive(HaishinKit.Mixer.Screens.ScreenFrame frame, TimeSpan pts, TimeSpan duration)
    {
        if (frame.Format != format || frame.Width != width || frame.Height != height ||
            pts.Ticks != 123 || duration <= TimeSpan.Zero)
            throw new InvalidDataException("Unexpected NVDEC playback picture.");
        layer = new(frame.Pixels, width, height, 0, 0, width, height) { Format = format };
        count++;
    }
    using var decoder = hlg ? registry.HlgDecoder!.Create(codec, Receive) : registry.CreateDecoder(codec, Receive);
    decoder.Push(packet, TimeSpan.FromTicks(123));
    decoder.Drain();
    using var retained = GpuPlaybackDecoderFactory.Retain(layer);
    if (count != 1 || (retained != null) != requireGpu)
        throw new InvalidDataException("Unexpected NVDEC playback route or picture count.");
#if WINDOWS
    if (retained != null && (retained is not DxgiVideoFrame dxgi || !dxgi.IsOnDevice(device)))
        throw new InvalidDataException("Wrong NVDEC playback device.");
#else
    if (retained != null && retained is not DmaBufFrame)
        throw new InvalidDataException("Expected a DMA-BUF.");
#endif
    decoder.Reset();
    using var evicted = GpuPlaybackDecoderFactory.Retain(layer);
    if (evicted != null) throw new InvalidDataException("Reset did not evict the playback picture.");
    var pixels = layer.Pixels.Span;
    if (retained != null)
    {
        byte[] copy = new byte[retained.ByteCount];
        if (!retained.TryCopyTo(copy) || !pixels.SequenceEqual(copy))
            throw new InvalidDataException("NVDEC retained picture changed after reset.");
    }
    CheckPattern(pixels, hlg, masked: false);
    Console.WriteLine($"PASS NVDEC {codec} {format} {(requireGpu ? "native" : "host fallback")} playback, reset and retention");
}

static void CheckVulkan(byte[] packet, bool hlg, bool direct)
{
    const int w = 320, h = 180;
    var registry = hlg ? CodecCapabilities.CreateHlgDecoderRegistry("vulkan", Av1, true, 1)
        : CodecCapabilities.CreateHardwareDecoderRegistry("vulkan", Av1, 1);
    VideoLayer layer = default;
    int count = 0;
    void Receive(HaishinKit.Mixer.Screens.ScreenFrame frame, TimeSpan pts, TimeSpan duration)
    {
        if (++count != 1 || pts.Ticks != 123 || frame.Width != w || frame.Height != h ||
            frame.Format != (hlg ? VideoLayerFormat.P010HlgBt2020 : VideoLayerFormat.Nv12Bt601))
            throw new InvalidDataException("Unexpected Vulkan picture.");
        layer = new(frame.Pixels, w, h, 0, 0, w, h) { Format = frame.Format };
    }
    using var decoder = hlg ? registry.HlgDecoder!.Create(Av1, Receive) : registry.CreateDecoder(Av1, Receive);
    decoder.Push(packet, TimeSpan.FromTicks(123));
    decoder.Drain();
    using var retained = GpuPlaybackDecoderFactory.Retain(layer);
    if (count != 1 || GpuPlaybackDecoderFactory.HasVulkanBuffer(layer) != direct ||
        (retained?.Storage == VideoSurfaceStorage.VulkanBuffer) != direct)
        throw new InvalidDataException("Unexpected Vulkan AV1 playback route.");
    using var mixer = hlg ? VideoCompositor.CreateHlg(VideoCompositorMode.Vulkan) : new VideoCompositor(VideoCompositorMode.Vulkan);
    var pixels = new byte[layer.Pixels.Length];
    var alpha = new byte[w * h];
    for (int row = 0; row < h; row++) alpha.AsSpan(row * w, w / 2).Fill(255);
    foreach (bool mask in new[] { false, true })
    {
        var source = mask ? layer with { Alpha = alpha, CornerRadius = 8 } : layer;
        if (hlg) mixer.ComposeHlg(w, h, [source], pixels);
        else mixer.Compose(w, h, [source], pixels);
        if (mixer.UsedVulkanDecoderBuffer != direct)
            throw new InvalidDataException("Vulkan composition used the wrong device path.");
        if (direct) CheckPattern(pixels, hlg, mask);
        else CheckPixel(pixels, false, 80, 44, 16, 128, 128);
        if (direct)
        {
            using var owned = mixer.TryComposeVulkanFrame(w, h, [source]);
            var copy = new byte[pixels.Length];
            if (owned == null || !mixer.UsedVulkanDecoderBuffer ||
                !owned.TryCopyTo(copy) || !pixels.AsSpan().SequenceEqual(copy))
                throw new InvalidDataException("Retained Vulkan output differs from the decoder buffer composition.");
        }
    }
    decoder.Reset();
    if (GpuPlaybackDecoderFactory.HasVulkanBuffer(layer) ||
        retained != null && (!retained.TryCopyTo(pixels) || !pixels.AsSpan().SequenceEqual(layer.Pixels.Span)))
        throw new InvalidDataException("Vulkan AV1 reset lost the retained picture.");
    Console.WriteLine($"PASS Vulkan AV1 HLG={hlg}, decoder buffer={direct}, dispatch, mask, readback and reset");
}

// 320x180 limited-range top and bottom bands, encoded with x264, x265 and
// SVT-AV1. SDR uses the 601 matrix, Main10 uses BT.2020 HLG.
static byte[] Pattern(VideoStreamCodec codec, bool hlg) => Convert.FromBase64String((codec, hlg) switch
{
    (H264AnnexB, false) => "AAAAAWdkAAys2UFBn58BagQEDIAAAAMAgAAAGQeKFMsAAAABaOvjyyLAAAABZYiEACv//tjn8yyYOVqzn1SpAmqXDqy93CpQNGUM7TyXqZgABJM01X8I0idGlYAmYAAEbDtIp1gtUQABNhf33z4OcUZJMGar+sNi5rRkv9WJavuecWyJQbKVPGWKHXvSnL9QAJedKtLaMplAu4OScMUR",
    (HevcAnnexB, false) => "AAAAAUABDAH//wFgAAADAJAAAAMAAAMAPJWYCQAAAAFCAQEBYAAAAwCQAAADAAADADygCggLn3llZpJMrwFqBAQMCAAAAwAIAAADAMhAAAAAAUQBwXK0YkAAAAEoAa8dZlLI99Cz/+/Tn35QU2Vrr6zWG148ECLeBTv3uwh8NeV2MqrcYzORxcOjqLKfV+EYoAGkRLuYLtbkAAJ3rAFfhAqdwZBonYAACRAAF4ABdAAAAwAiYA==",
    (HevcAnnexB, true) => "AAAAAUABDAH//wIgAAADAJAAAAMAAAMAPJWYCQAAAAFCAQECIAAAAwCQAAADAAADADygCggLn22WVmkkyvAWoSJBIIAAAAMAgAAADIQAAAABRAHBcrRiQAAAASgBrx1nKv730LP/8CifZEFLXY1RqiT+jJwEEGJu1RYiwvNVXYyqtxk/n1wcNE1Udvdg4AAAAwAAKDqHfsFeAfYZAAADAAC+wreoAAAHFnQ3gAACTHqNQAABdB1cwKeAAYAAGuAD2ADFAGJA",
    (Av1, false) => "EgAKDgIAAAUh5/ZiV8iBAQMCMlwQAIsAgUUIIEAAAAMlBZiU/+6o/52j3YbaXIPiEwdxUKrtZ5Bg1L5R5aBacIu3MLaqofBxoSomeflEc/Rh1e+7gkvSHkjXhpHYZvrFqdg8SIBeG4TaWcSQV7Bp1w==",
    (Av1, true) => "EgAKDgIAAAUh5/ZiV8qEiQSCMloQAItAgccMME+AAAMlBcSnf8YvP5R/fYbQyTDwvVgKfllCXp5VfSUGq8YvJCkbRxcOIVL8jEyZoSOO4v14crRTqeNiF7M0RKFS+TVi2pTBZtsBE+8I8TWeyJQ=",
    _ => throw new ArgumentOutOfRangeException(nameof(codec))
});

static void CheckPattern(ReadOnlySpan<byte> pixels, bool hlg, bool masked)
{
    CheckPixel(pixels, hlg, 80, 44, 72, 104, 164);
    CheckPixel(pixels, hlg, 80, 134, 144, 156, 92);
    CheckPixel(pixels, hlg, 240, 44, masked ? 16 : 72, masked ? 128 : 104, masked ? 128 : 164);
    CheckPixel(pixels, hlg, 240, 134, masked ? 16 : 144, masked ? 128 : 156, masked ? 128 : 92);
}

static void CheckPixel(ReadOnlySpan<byte> pixels, bool hlg, int x, int y, int luma, int u, int v)
{
    const int width = 320, height = 180;
    int stride = hlg ? 2 : 1;
    int uv = (width * height + y / 2 * width + x) * stride + stride - 1;
    int yy = pixels[(y * width + x) * stride + stride - 1];
    if (Math.Abs(yy - luma) > 5 || Math.Abs(pixels[uv] - u) > 5 || Math.Abs(pixels[uv + stride] - v) > 5)
        throw new InvalidDataException($"Unexpected YUV at ({x},{y}): {yy}, {pixels[uv]}, {pixels[uv + stride]}.");
}
