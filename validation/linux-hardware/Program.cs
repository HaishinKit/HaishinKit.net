using HaishinKit.Codecs;
using HaishinKit.Codecs.Linux;
using HaishinKit.Codecs.VulkanVideo;
using HaishinKit.Streaming;

var settings = new VideoEncoderSettings(320, 180, 30, 500_000) { GopSize = 12 };
bool testedReordering = false;
foreach (var backend in new[] { "nvenc", "vaapi" })
foreach (var codec in new[] { VideoStreamCodec.H264AnnexB, VideoStreamCodec.HevcAnnexB })
{
    bool avc = codec == VideoStreamCodec.H264AnnexB;
    if (!args.Contains($"--{backend}-{(avc ? "avc" : "hevc")}")) continue;
    testedReordering = true;
    var factory = new LinuxHardwareVideoEncoderFactory(backend);
    int limit = backend == "nvenc" ? 4 : 16;
    var reordered = settings with { H264Profile = avc ? 100 : null, H264Level = avc ? 32u : null, MaxBFrames = 2 };
    Check(!factory.IsAvailable(codec, reordered with { H264Profile = 66 }), "Baseline with B-frames");
    Check(!factory.IsAvailable(codec, reordered with { MaxBFrames = limit + 1 }), "Invalid reorder depth");
    Check(!factory.IsAvailable(VideoStreamCodec.HevcAnnexB, reordered with { H264Level = 32 }), "AVC options accepted for HEVC");
    var route = CodecCapabilities.GetBFrameEncoder(codec, backend) ?? throw new Exception($"Missing {backend} reorder route");
    Check(route.FactoryIdentifier == factory.Identifier && route.MaxBFrames == limit, $"Wrong {backend} reorder route");
    var registry = CodecCapabilities.CreateHardwareRegistry(backend, codec);
    var pixels = new byte[settings.Width * settings.Height * 3 / 2];
    Array.Fill(pixels, (byte)128);
    foreach (int? profile in avc ? new int?[] { 66, 77, 100 } : new int?[] { null })
    {
        var options = reordered with { H264Profile = profile, MaxBFrames = profile == 66 ? 0 : 2 };
        using var encoder = registry.CreateEncoder(codec, options, route.FactoryIdentifier);
        const int count = 25;
        var packets = new List<EncodedSample>();
        var times = Enumerable.Range(0, count).Select(i => 123L + i * 333333L).ToArray();
        for (int i = 0; i < count; ++i)
        {
            pixels.AsSpan(0, settings.Width * settings.Height).Fill((byte)(60 + 4 * i));
            if (i == 9) encoder.RequestKeyFrame();
            if (i == 16) Check(encoder.SetTargetBitrate(400000) == 400000, "Bitrate change");
            packets.AddRange(encoder.Encode(pixels, times[i], 333333));
        }
        packets.AddRange(encoder.Drain());
        Check(encoder.Drain().Count == 0, "Repeated drain");
        Check(packets.Select(sample => sample.Timestamp).Order().SequenceEqual(times), "Missing or duplicate PTS");
        Check(packets.First().IsKeyFrame == true &&
            packets.Single(sample => sample.Timestamp == times[9]).IsKeyFrame == true, "Missing IDR");
        Check(packets.Select(sample => sample.Timestamp).SequenceEqual(times) == (options.MaxBFrames == 0), "Reordering");
        Check(packets.All(s => s.DecodeTimestamp == (options.MaxBFrames == 0 ? s.Timestamp : (long?)null)), "Invalid DTS");
        var data = packets.First().Data;
        if (avc)
        {
            int sps = data.AsSpan().IndexOf(new byte[] { 0, 0, 1, 0x67 });
            Check(sps >= 0 && sps + 6 < data.Length && data[sps + 4] == profile && data[sps + 6] == options.H264Level,
                "SPS profile/level");
        }
        else
            Check(HasNal(data, 32, true) && HasNal(data, 33, true) && HasNal(data, 34, true), "HEVC parameter sets");
        if (args.Contains("--decode"))
        {
            int decoded = 0;
            using var decoder = registry.CreateDecoder(codec, (_, _, _) => ++decoded);
            foreach (var sample in packets) decoder.Push(sample.Data, TimeSpan.FromTicks(sample.Timestamp));
            decoder.Drain();
            Check(decoded == count, $"Missing decoded {codec} frames");
        }
        Console.WriteLine($"PASS {backend} {codec} B={options.MaxBFrames}, timing, IDR and drain");
    }
}
if (testedReordering) return;
IVideoEncoderFactory[] factories =
[
    new LinuxHardwareVideoEncoderFactory("nvenc"),
    new LinuxHardwareVideoEncoderFactory("vaapi"),
    new VulkanVideoEncoderFactory()
];
foreach (var factory in factories)
{
    var registry = new VideoCodecRegistry();
    var id = factory.Identifier;
    registry.RegisterEncoder(factory);
    if (id == "vaapi")
    {
        Check(factory.Codecs.Contains(VideoStreamCodec.HevcAnnexB) && factory.Codecs.Contains(VideoStreamCodec.Av1),
            "Missing VA-API HEVC or AV1");
        var invalid = settings with { MaxBFrames = 1, H264Profile = 66 };
        Check(!factory.IsAvailable(VideoStreamCodec.H264AnnexB, invalid), "VA-API accepted Baseline with B pictures");
        Check(!factory.IsAvailable(VideoStreamCodec.HevcAnnexB, invalid), "VA-API accepted AVC settings for HEVC");
        Check(!factory.IsAvailable(VideoStreamCodec.H264AnnexB, settings with { MaxBFrames = 1, GopSize = 2 }),
            "VA-API accepted B pictures in a two-picture closed GOP");
    }
    Check(!factory.IsAvailable(VideoStreamCodec.Vp9, settings), "Unexpected VP9 support");
    Check(!factory.IsAvailable(VideoStreamCodec.H264AnnexB, settings with { Width = 319 }), "Odd NV12 width");
    foreach (var codec in factory.Codecs)
    {
        if (!factory.IsAvailable(codec, settings))
        {
            Console.WriteLine($"SKIP {id} {codec} unavailable");
            Check(!args.Contains($"{id}/{codec}"), "Required GPU codec unavailable");
            continue;
        }
        using var encoder = registry.CreateEncoder(codec, settings, id);
        var pixels = new byte[settings.Width * settings.Height * 3 / 2];
        Array.Fill(pixels, (byte)128);
        int decoded = 0;
        using var decoder = args.Contains("--decode") ? registry.CreateDecoder(codec, (frame, _, _) =>
        {
            Check(frame.Width == settings.Width && frame.Height == settings.Height, "Frame dimensions");
            var data = frame.Pixels.Span;
            Check(Math.Abs(data[settings.Width] - (80 + decoded)) < 10, "Decoded luma");
            Check(Math.Abs(data[settings.Width * settings.Height] - 128) < 10, "Decoded chroma");
            ++decoded;
        }) : null;
        int lastKey = -1;
        for (int i = 0; i < 24; ++i)
        {
            pixels.AsSpan(0, settings.Width * settings.Height).Fill((byte)(80 + i));
            if (i == 4) encoder.RequestKeyFrame();
            if (i == 8) Check(encoder.SetTargetBitrate(400_000) == 400_000, "Bitrate change");
            long pts = 123 + i * 333333;
            var sample = encoder.Encode(pixels, pts, 333333).Single();
            Check(sample.Timestamp == pts && sample.DecodeTimestamp == pts, "Timing");
            Check(sample.Data.Length > 4, "Empty frame");
            if (i is 0 or 4 || (i == 8 && id == "vulkan")) Check(sample.IsKeyFrame == true, "Missing requested IDR");
            if (sample.IsKeyFrame == true)
            {
                lastKey = i;
                if (codec == VideoStreamCodec.Av1)
                    Check(HasSequenceHeader(sample.Data), "Missing AV1 sequence header");
                if (codec == VideoStreamCodec.H264AnnexB)
                    Check(HasNal(sample.Data, 7) && HasNal(sample.Data, 8) && HasNal(sample.Data, 5), "AVC headers");
                if (codec == VideoStreamCodec.HevcAnnexB)
                    Check(HasNal(sample.Data, 32, true) && HasNal(sample.Data, 33, true) && HasNal(sample.Data, 34, true), "HEVC headers");
            }
            decoder?.Push(sample.Data, TimeSpan.FromTicks(pts));
            Check(i - lastKey < 12, "GOP exceeded");
        }
        Check(encoder.Drain().Count == 0, "Unexpected delayed output");
        decoder?.Drain();
        Check(decoder == null || decoded == 24, "Missing decoded frames");
        Console.WriteLine($"PASS {id} {codec}");
    }
}

static bool HasSequenceHeader(ReadOnlySpan<byte> bytes)
{
    int pos = 0;
    while (pos < bytes.Length)
    {
        byte header = bytes[pos++];
        if ((header & 0x83) != 2) return false;
        if ((header & 4) != 0) ++pos;
        int length = 0, shift = 0;
        while (true)
        {
            if (pos >= bytes.Length || shift > 21) return false;
            byte part = bytes[pos++];
            length |= (part & 127) << shift;
            if (part < 128) break;
            shift += 7;
        }
        if (length > bytes.Length - pos) return false;
        if ((header >> 3) == 1 && length > 0) return true;
        pos += length;
    }
    return false;
}

static bool HasNal(byte[] bytes, int type, bool hevc = false)
{
    for (int i = 3; i < bytes.Length; i++)
        if (bytes[i - 3] == 0 && bytes[i - 2] == 0 && bytes[i - 1] == 1 &&
            (hevc ? (bytes[i] >> 1) & 63 : bytes[i] & 31) == type) return true;
    return false;
}

static void Check(bool condition, string error)
{
    if (!condition) throw new Exception(error);
}
