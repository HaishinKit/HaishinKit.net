using HaishinKit.Codecs;
using HaishinKit.Codecs.VideoToolbox;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Streaming;

if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();
if (args is ["--av1-auxiliary"]) { Av1Validation.Auxiliary(); return; }
if (args is ["--av1-gpu"] or ["--av1-gpu-fallback"])
{
    bool fallback = args[0] == "--av1-gpu-fallback";
    Av1GpuPlayback.Run(fallback);
    if (fallback)
    {
        var factory = new GpuPlaybackDecoderFactory(VideoStreamCodec.Av1);
        PlaybackPictureReuseCheck.Run("VideoToolbox to libaom AV1",
            output => factory.Create(VideoStreamCodec.Av1, output), Av1GpuPlayback.Sdr);
        PlaybackPictureReuseCheck.Run("VideoToolbox to libaom AV1",
            output => new VideoToolboxAv1Decoder(output, hlg: true), Av1GpuPlayback.Hlg, hlg: true);
    }
    return;
}
if (args is ["--av1"] or ["--hardware-av1"]) { Av1Validation.Run(args[0] == "--hardware-av1"); return; }
if (args.FirstOrDefault() == "--hlg-rtmp") { await HlgEncoderValidation.Loopback(VideoStreamCodec.HevcAnnexB); return; }
if (args.FirstOrDefault() == "--av1-hlg-rtmp") { await HlgEncoderValidation.Loopback(VideoStreamCodec.Av1); return; }
if (args.FirstOrDefault() == "--hlg-encode") { HlgEncoderValidation.Run(args[1]); return; }
if (args.FirstOrDefault() == "--file") { FileDecoderValidation.Run(); return; }
if (args.FirstOrDefault() == "--external") { ExternalFrames.Run(args[1], args[2], args.Contains("--low-delay")); return; }
if (args.FirstOrDefault() == "--durations") { DurationValidation.Run(); return; }
if (args.FirstOrDefault() == "--optional-header") { OptionalHeaderValidation.Run(args[1]); return; }
if (args.FirstOrDefault() == "--headers") { HeaderValidation.Run(); return; }
string directory = Path.GetFullPath(args.FirstOrDefault() ?? "build/macos-videotoolbox");
Directory.CreateDirectory(directory);
foreach (var codec in new[] { VideoStreamCodec.H264AnnexB, VideoStreamCodec.HevcAnnexB })
{
    const int width = 160, height = 96;
    var times = new List<long>();
    using var decoder = VideoCodec.CreateDecoder(codec, (frame, pts, duration) =>
    {
        if (frame.Width != width || frame.Height != height || duration <= TimeSpan.Zero ||
            Math.Abs(frame.Pixels.Span[0] - 80) > 10 || Math.Abs(frame.Pixels.Span[width * height] - 100) > 10 ||
            Math.Abs(frame.Pixels.Span[width * height + 1] - 150) > 10)
            throw new InvalidDataException($"Incorrect {codec} decoded image.");
        times.Add(pts.Ticks);
    }, factoryIdentifier: "video-toolbox");
    using var encoder = VideoCodec.CreateEncoder(codec, new(width, height, 30, 400000), factoryIdentifier: "video-toolbox");
    var pixels = new byte[width * height * 3 / 2];
    pixels.AsSpan(0, width * height).Fill(80);
    for (int i = width * height; i < pixels.Length; i += 2) { pixels[i] = 100; pixels[i + 1] = 150; }
    Expect<ArgumentException>(() => encoder.Encode(pixels.AsSpan(1), 0, 333333));
    Expect<ArgumentException>(() => decoder.Push([], TimeSpan.Zero));
    Expect<InvalidDataException>(() => decoder.Push(new byte[] { 1, 2, 3 }, TimeSpan.Zero));
    decoder.Reset();
    byte[] first = [];
    using var file = File.Create(Path.Combine(directory, codec == VideoStreamCodec.H264AnnexB ? "video.h264" : "video.h265"));
    for (int i = 0; i < 24; i++)
    {
        if (i == 12)
        {
            decoder.Drain(); decoder.Reset(); encoder.RequestKeyFrame();
            if (encoder.SetTargetBitrate(500000) != 500000) throw new InvalidDataException("Bitrate update failed.");
        }
        long pts = i * 333333L;
        var packet = encoder.Encode(pixels, pts, 333333).Single();
        if (packet.Timestamp != pts || packet.DecodeTimestamp != pts || i % 12 == 0 && packet.IsKeyFrame != true)
            throw new InvalidDataException("Incorrect keyframe or timestamp.");
        if (i == 0) first = packet.Data;
        file.Write(packet.Data);
        decoder.Push(packet.Data, TimeSpan.FromTicks(pts));
    }
    decoder.Drain(); decoder.Drain();
    if (!times.SequenceEqual(Enumerable.Range(0, 24).Select(i => i * 333333L)) || encoder.Drain().Count != 0)
        throw new InvalidDataException($"Incorrect {codec} frame count, order or timestamps.");
    Expect<InvalidOperationException>(() => decoder.Push(first, TimeSpan.Zero));
    decoder.Reset();
    decoder.Push(first, TimeSpan.Zero); decoder.Drain();
    if (times.Count != 25) throw new InvalidDataException("Reset did not restore decoding.");
    decoder.Dispose(); encoder.Dispose();
    Expect<ObjectDisposedException>(() => decoder.Push(first, TimeSpan.Zero));
    Expect<ObjectDisposedException>(() => encoder.Encode(pixels, 0, 333333));

    int disposeCallbacks = 0;
    VideoCodec? disposing = null;
    disposing = VideoCodec.CreateDecoder(codec, (_, _, _) => { disposeCallbacks++; disposing!.Dispose(); });
    disposing.Push(first, TimeSpan.Zero);
    // Temporal processing can defer the first frame until Drain.
    try { disposing.Drain(); } catch (ObjectDisposedException) { }
    disposing.Dispose();
    if (disposeCallbacks != 1) throw new InvalidDataException("Missing or repeated dispose callback.");
    VideoCodec? resetting = null;
    bool reset = false;
    resetting = VideoCodec.CreateDecoder(codec, (_, _, _) => { if (!reset) { reset = true; resetting!.Reset(); } });
    resetting.Push(first, TimeSpan.Zero);
    resetting.Drain();
    resetting.Dispose();
    if (!reset) throw new InvalidDataException("Missing reset callback.");
    var dimensions = new List<(int Width, int Height, long Pts)>();
    using (var changing = VideoCodec.CreateDecoder(codec,
        (frame, pts, _) => dimensions.Add((frame.Width, frame.Height, pts.Ticks))))
    {
        foreach (var size in new[] { (Width: 160, Height: 96), (Width: 192, Height: 128) })
        {
            using var source = VideoCodec.CreateEncoder(codec, new(size.Width, size.Height, 30, 400000) { H264Profile = codec == VideoStreamCodec.H264AnnexB ? 100 : null });
            var image = Enumerable.Repeat((byte)128, size.Width * size.Height * 3 / 2).ToArray();
            long pts = size.Width == 160 ? 0 : TimeSpan.TicksPerSecond;
            changing.Push(source.Encode(image, pts, 333333).Single().Data, TimeSpan.FromTicks(pts));
        }
        changing.Drain();
    }
    if (!dimensions.SequenceEqual(new[] { (160, 96, 0L), (192, 128, TimeSpan.TicksPerSecond) }))
        throw new InvalidDataException("Parameter-set/format change lost frames or timestamps.");
    Console.WriteLine($"PASS {codec}: 24 frames, pixels/PTS/keyframes/bitrate/drain/reset/disposal and callback lifecycle");
}

static void Expect<T>(Action action) where T : Exception
{
    try { action(); } catch (T) { return; }
    throw new InvalidOperationException($"Expected {typeof(T).Name}.");
}
