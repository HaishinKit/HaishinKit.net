using HaishinKit.Codecs;
using HaishinKit.Codecs.Linux;
using HaishinKit.Streaming;

if (args is ["--av1-gpu"])
{
    if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
    Av1GpuPlayback.Run();
    return;
}

IVideoDecoderFactory[] factories = [new NvdecVideoDecoderFactory(), new VaapiVideoDecoderFactory()];
var required = args.ToHashSet(StringComparer.Ordinal);
foreach (var factory in factories)
    Check(!factory.IsAvailable(VideoStreamCodec.Vp9), "Unexpected VP9 support");
var settings = new VideoEncoderSettings(320, 180, 25, 500_000) { GopSize = 8 };
const long interval = 400000;
foreach (var factory in factories)
foreach (var codec in factory.Codecs)
{
    var route = $"{factory.Identifier}/{codec}";
    if (required.Count > 0 && !required.Contains(route)) continue;
    if (OperatingSystem.IsLinux())
        Check(CodecCapabilities.HardwareDecoders.Contains((factory.Identifier, codec)), $"Missing {route} route");
    if (!factory.IsAvailable(codec))
    {
        var probe = CodecCapabilities.ProbeDecoder(codec, factory.Identifier);
        Check(!probe.Available, $"Unexpected fallback for {route}");
        Console.WriteLine($"SKIP {route} {probe.Status} (strict selection checked)");
        Check(!required.Contains(route), $"Required GPU codec unavailable: {route}");
        continue;
    }

    var registry = CodecCapabilities.CreateHardwareDecoderRegistry(factory.Identifier, codec);
    int luma = settings.Width * settings.Height;
    var pixels = new byte[luma * 3 / 2];
    var packets = new List<byte[]>();
    if (codec == VideoStreamCodec.HevcAnnexB)
        packets = HevcSdrFixture.Pictures();
    else
    {
        using var encoder = registry.CreateEncoder(codec, settings);
        for (int i = luma; i < pixels.Length; i += 2)
        {
            pixels[i] = 104;
            pixels[i + 1] = 152;
        }
        for (int i = 0; i < 16; i++)
        {
            pixels.AsSpan(0, luma).Fill((byte)(64 + 6 * i));
            packets.Add(encoder.Encode(pixels, i * interval, interval).Single().Data);
        }
        Check(encoder.Drain().Count == 0, "Unexpected encoder delay");
    }
    long start = 123;
    int decoded = 0;
    ReadOnlyMemory<byte> first = default;
    using var decoder = registry.CreateDecoder(codec, (frame, pts, duration) =>
    {
        Check(frame.Width == settings.Width && frame.Height == settings.Height, "Dimensions");
        Check(pts.Ticks == start + decoded * interval, $"Frame {decoded} PTS {pts.Ticks}");
        Check(duration > TimeSpan.Zero && (decoded == 0 || duration.Ticks == interval), "Duration");
        var data = frame.Pixels.Span;
        Check(data.Length == pixels.Length, "NV12 size");
        Check(Math.Abs(data[luma - settings.Width] - (64 + 6 * decoded)) < 8, $"Luma {data[luma - settings.Width]}");
        Check(Math.Abs(data[luma] - 104) < 8 && Math.Abs(data[luma + 1] - 152) < 8, $"Chroma {data[luma]} {data[luma + 1]}");
        if (first.IsEmpty) first = frame.Pixels;
        decoded++;
    });

    decoder.Push(packets[0], TimeSpan.FromTicks(start));
    for (int pass = 0; pass < 2; pass++)
    {
        decoder.Reset();
        start += 10_000_000_000;
        decoded = 0;
        for (int i = 0; i < packets.Count; i++)
            decoder.Push(packets[i], TimeSpan.FromTicks(start + i * interval), TimeSpan.FromTicks(i * interval));
        decoder.Drain();
        decoder.Drain();
        Check(decoded == packets.Count, $"Decoded {decoded} of {packets.Count}");
        Check(Math.Abs(first.Span[0] - 64) < 8, "Retained frame was modified");
        try
        {
            decoder.Push(packets[0], TimeSpan.Zero);
            throw new Exception("Push after drain succeeded");
        }
        catch (InvalidOperationException) { }
    }
    Console.WriteLine($"PASS {route}");
}
foreach (var option in required)
    Check(factories.Any(f => f.Codecs.Any(c => $"{f.Identifier}/{c}" == option)), $"Unknown route: {option}");

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}
