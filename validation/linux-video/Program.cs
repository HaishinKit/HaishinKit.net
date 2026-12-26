using HaishinKit.Codecs.Aom;
using HaishinKit.Codecs;
using HaishinKit.Streaming;

if (args.Contains("--vpx-rtmp"))
{
    await VpxRtmpValidation.Run();
    return;
}

if (OperatingSystem.IsLinux())
{
    var pictures = HevcSdrFixture.Pictures();
    int decoded = 0;
    using var hevc = VideoCodec.CreateDecoder(VideoStreamCodec.HevcAnnexB, (frame, pts, duration) =>
    {
        var pixels = frame.Pixels.Span;
        if (frame.Width != 320 || frame.Height != 180 || pts.Ticks != decoded * 400000L ||
            Math.Abs(pixels[0] - (64 + 6 * decoded)) >= 8 || Math.Abs(pixels[320 * 180] - 104) >= 8 ||
            Math.Abs(pixels[320 * 180 + 1] - 152) >= 8)
            throw new InvalidDataException($"Invalid HEVC frame {decoded}.");
        decoded++;
    }, factoryIdentifier: "linux-software");
    for (int pass = 0; pass < 2; pass++)
    {
        if (pass > 0) hevc.Reset();
        decoded = 0;
        for (int i = 0; i < pictures.Count; i++)
            hevc.Push(pictures[i], TimeSpan.FromTicks(i * 400000L));
        hevc.Drain();
        if (decoded != pictures.Count) throw new InvalidDataException("Missing HEVC pictures.");
    }
    Console.WriteLine("HEVC software playback, timestamps, reset and drain passed.");
    PlaybackPictureReuseCheck.Run("libde265 HEVC",
        output => new VideoCodecRegistry().CreateDecoder(VideoStreamCodec.HevcAnnexB, output, "linux-software"),
        pictures[0]);
}

{
    const VideoStreamCodec codec = VideoStreamCodec.Av1;
    using var encoder = VideoCodec.CreateEncoder(codec, new(160, 96, 30, 400000) { GopSize = 15 });
    var times = new List<long>();
    using var decoder = VideoCodec.CreateDecoder(codec, (frame, pts, duration) =>
    {
        if (frame.Width != 160 || frame.Height != 96 || duration <= TimeSpan.Zero ||
            Math.Abs(frame.Pixels.Span[0] - 80) > 10 || Math.Abs(frame.Pixels.Span[160*96] - 100) > 10 ||
            Math.Abs(frame.Pixels.Span[160*96+1] - 150) > 10)
            throw new Exception($"Invalid {codec} output.");
        times.Add(pts.Ticks);
    });
    var pixels = new byte[160*96*3/2];
    pixels.AsSpan(0,160*96).Fill(80);
    for (int n = 160*96; n < pixels.Length; n+=2) { pixels[n] = 100; pixels[n+1] = 150; }
    for (int i = 0; i < 24; i++)
    {
        if (i == 12)
        {
            decoder.Drain();
            decoder.Reset();
            encoder.RequestKeyFrame();
            if (encoder.SetTargetBitrate(500000) != 500000) throw new Exception("Bitrate update failed.");
        }
        long time = i * 333333L;
        var packet = encoder.Encode(pixels, time, 333333).Single();
        if (packet.Timestamp != time || (i % 12 == 0 && packet.IsKeyFrame != true))
            throw new Exception("Keyframe or timing mismatch.");
        decoder.Push(packet.Data, TimeSpan.FromTicks(packet.Timestamp));
    }
    decoder.Drain();
    if (encoder.Drain().Count != 0 || !times.SequenceEqual(Enumerable.Range(0,24).Select(i => i*333333L)))
        throw new Exception($"Invalid {codec} presentation sequence: {string.Join(",", times)}");
    Console.WriteLine($"{codec} NV12, 24 timestamps, reset, forced keyframe, bitrate and drain passed.");
}

if (args.Contains("--hlg"))
{
    using var encoder = new Av1HlgVideoEncoder(160, 96, 30, 400000);
    var sample = encoder.Encode(new byte[160 * 96 * 3], 0, 333333).Single();
    var factory = new AomHlgDecoder();
    int received = 0;
    IVideoDecoder? decoder = null;
    decoder = factory.Create(VideoStreamCodec.Av1, (frame, _, _) =>
    {
        if (frame.Format != HaishinKit.Mixer.Video.VideoLayerFormat.P010HlgBt2020)
            throw new Exception("Expected P010 HLG.");
        received++;
        decoder!.Dispose();
    });
    using (decoder) decoder.Push(sample.Data, TimeSpan.Zero);
    if (received != 1) throw new Exception("Expected one HLG frame.");
    Console.WriteLine("AV1 HLG callback disposal passed.");
}
