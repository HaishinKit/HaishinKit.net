using HaishinKit.Codecs;
using HaishinKit.Streaming;

if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
if (args.Contains("--capabilities-only"))
{
    // Run from an output directory without native bridges to isolate explicit registrations.
    var method = typeof(HaishinKit.Streaming.Rtmp.RtmpInput).GetMethod("GetPlaybackFourCc",
        System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
    string[] Capabilities(VideoCodecRegistry registry, bool hlg = false) => (string[])method.Invoke(null, [null, hlg, false, registry])!;
    var baseline = Capabilities(new());
    if (OperatingSystem.IsMacOS() && baseline.Contains("avc1"))
        throw new InvalidOperationException("Run capability validation without the VideoToolbox bridge.");
    var avcRegistry = new VideoCodecRegistry();
    avcRegistry.Register(new CapabilityFactory(VideoStreamCodec.H264AnnexB));
    if (!Capabilities(avcRegistry).Contains("avc1") || Capabilities(avcRegistry, hlg: true).Contains("avc1"))
        throw new InvalidDataException("Incorrect registered H.264 decoder advertisement.");
    if (baseline.Contains("vp08") || baseline.Contains("vp09"))
        throw new InvalidOperationException("Run capability validation without the libvpx bridge in the output/search path.");
    foreach (var codec in new[] { VideoStreamCodec.Vp8, VideoStreamCodec.Vp9 })
    {
        var registry = new VideoCodecRegistry();
        registry.Register(new CapabilityFactory(codec));
        if (Capabilities(registry, hlg: true).Any(c => c is "vp08" or "vp09"))
            throw new InvalidDataException("VP8/VP9 must not be offered for HLG playback.");
        var capabilities = Capabilities(registry);
        if (capabilities.Contains("vp08") != (codec == VideoStreamCodec.Vp8) ||
            capabilities.Contains("vp09") != (codec == VideoStreamCodec.Vp9))
            throw new InvalidDataException($"Incorrect registered {codec} capabilities.");
    }
    Console.WriteLine("PASS registered VP8-only and VP9-only RTMP capabilities without libvpx bridge");
    return;
}
if (args.Contains("--drain-colors-only")) { DrainColorValidation.Run(); return; }
if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();
string output =
 Path.GetFullPath(args.Length == 0 ? "build/macos-video" : args[0]);
Directory.CreateDirectory(output);
const int width = 160, height = 96;
foreach (var codec in new[] { VideoStreamCodec.Vp8, VideoStreamCodec.Vp9, VideoStreamCodec.Av1 })
{
    using var encoder = VideoCodec.CreateEncoder(codec, new(width, height, 30, 400000));
    var times = new List<long>();
    using var decoder = VideoCodec.CreateDecoder(codec, (frame, pts, duration) =>
    {
        if (frame.Width != width || frame.Height != height || duration <= TimeSpan.Zero ||
            Math.Abs(frame.Pixels.Span[0] - 80) > 10 ||
            Math.Abs(frame.Pixels.Span[width * height] - 100) > 10 ||
            Math.Abs(frame.Pixels.Span[width * height + 1] - 150) > 10)
            throw new InvalidDataException($"Invalid {codec} decoded image.");
        times.Add(pts.Ticks);
    });
    var pixels = new byte[width * height * 3 / 2];
    pixels.AsSpan(0, width * height).Fill(80);
    for (int i = width * height; i < pixels.Length; i += 2) { pixels[i] = 100; pixels[i + 1] = 150; }
    Expect<ArgumentException>(() => encoder.Encode(pixels.AsSpan(1), 0, 333333));
    string fourcc = codec switch { VideoStreamCodec.Vp8 => "VP80", VideoStreamCodec.Vp9 => "VP90", _ => "AV01" };
    using var file = File.Create(Path.Combine(output, fourcc + ".ivf"));
    using var writer = new BinaryWriter(file);
    writer.Write("DKIF"u8); writer.Write((ushort)0); writer.Write((ushort)32);
    writer.Write(System.Text.Encoding.ASCII.GetBytes(fourcc));
    writer.Write((ushort)width); writer.Write((ushort)height);
    writer.Write(10000000u); writer.Write(1u); writer.Write(24u); writer.Write(0u);
    int bytes = 0;
    for (int i = 0; i < 24; i++)
    {
        if (i == 12) {
            decoder.Drain(); decoder.Reset(); encoder.RequestKeyFrame();
            if (encoder.SetTargetBitrate(500000) != 500000) throw new InvalidDataException("Bitrate update failed.");
        }
        long time = i * 333333L;
        var packet = encoder.Encode(pixels, time, 333333).Single();
        if (packet.Timestamp != time || i % 12 == 0 && packet.IsKeyFrame != true)
            throw new InvalidDataException("Keyframe/timestamp mismatch.");
        writer.Write((uint)packet.Data.Length); writer.Write((ulong)time); writer.Write(packet.Data);
        bytes += packet.Data.Length;
        decoder.Push(packet.Data, TimeSpan.FromTicks(time));
    }
    decoder.Drain();
    if (encoder.Drain().Count != 0 || !times.SequenceEqual(Enumerable.Range(0, 24).Select(i => i * 333333L)))
        throw new InvalidDataException($"Invalid decoded timestamps for {codec}.");
    encoder.Dispose();
    Expect<ObjectDisposedException>(() => encoder.Encode(pixels, 0, 333333));
    Console.WriteLine($"PASS {codec}: 24 decoded frames, {bytes} bytes, NV12 values/timestamps/reset/keyframe/bitrate/disposal");
}

static void Expect<T>(Action action) where T : Exception
{
    try { action(); } catch (T) { return; }
    throw new InvalidOperationException($"Expected {typeof(T).Name}.");
}

sealed class CapabilityFactory(VideoStreamCodec codec) : IVideoDecoderFactory
{
    public string Identifier => "capability-validation";
    public IReadOnlyCollection<VideoStreamCodec> Codecs => [codec];
    public bool IsAvailable(VideoStreamCodec candidate) => candidate == codec;
    public IVideoDecoder Create(VideoStreamCodec candidate, VideoDecoderOutput output) =>
        throw new NotSupportedException("Capability validation does not instantiate a decoder.");
}
