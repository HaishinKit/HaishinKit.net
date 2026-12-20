using HaishinKit.Codecs;
using HaishinKit.Streaming;

internal static class HeaderValidation
{
    internal static void Run()
    {
        foreach (int profile in new[] { 66, 77, 100 })
        {
            using var explicitLevel = VideoCodec.CreateEncoder(VideoStreamCodec.H264AnnexB,
                new(854, 480, 30, 640000) { H264Profile = profile, H264Level = 32 });
            var sample = explicitLevel.Encode(Pixels(854, 480), 0, 333333).Single();
            var header = Headers(sample.Data);
            if (header.Length < 8 || header[5] != profile || header[7] != 32)
                throw new InvalidDataException("VideoToolbox did not honor the requested AVC profile and level.");
        }
        Console.WriteLine("PASS: Baseline, Main and High AVC level 3.2 in emitted SPS.");
        foreach (int profile in new[] { 66, 77, 100 })
        foreach (var size in new[] { (Width: 1280, Height: 720), (Width: 1920, Height: 1080) })
        {
            using var encoder = Open(size.Width, size.Height, profile);
            CheckHeader(encoder, size.Width, size.Height, profile == 77 ? -333333 : 0);
            Console.WriteLine($"PASS AVC header {profile} {size.Width}x{size.Height}, cache and first live timestamp");
        }
        using (var first = Open(1280, 720, 66))
        using (var second = Open(1920, 1080, 100))
        {
            CheckHeader(first, 1280, 720, 0);
            CheckHeader(second, 1920, 1080, -333333);
            first.RequestKeyFrame(); second.RequestKeyFrame();
            if (first.Encode(Pixels(1280, 720), 333333, 333333).Single().IsKeyFrame != true ||
                second.Encode(Pixels(1920, 1080), 0, 333333).Single().IsKeyFrame != true)
                throw new InvalidDataException("Interleaved encoder keyframes changed after header queries.");
        }
        using (var encoder = Open(1280, 720, 66))
        {
            _ = encoder.ReadSequenceHeader();
            encoder.SetTargetBitrate(100_000_000);
            CheckHeader(encoder, 1280, 720, 0);
            encoder.SetTargetBitrate(500000);
            encoder.RequestKeyFrame();
            var actual = Headers(encoder.Encode(Pixels(1280, 720), 333333, 333333).Single().Data);
            if (!actual.SequenceEqual(encoder.ReadSequenceHeader()!))
                throw new InvalidDataException("Header cache did not follow the live bitrate-change IDR.");
        }
        Console.WriteLine("PASS interleaved sessions, keyframe requests and bitrate-change headers");
    }

    private static IVideoEncoder Open(int width, int height, int profile) => VideoCodec.CreateEncoder(
        VideoStreamCodec.H264AnnexB, new(width, height, 30, 3_000_000) { H264Profile = profile }, factoryIdentifier: "video-toolbox");

    private static byte[] Pixels(int width, int height)
    {
        var pixels = new byte[width * height * 3 / 2];
        pixels.AsSpan(0, width * height).Fill(80);
        for (int i = width * height; i < pixels.Length; i += 2) { pixels[i] = 100; pixels[i + 1] = 150; }
        return pixels;
    }

    private static void CheckHeader(IVideoEncoder encoder, int width, int height, long time)
    {
        byte[] header = encoder.ReadSequenceHeader() ?? throw new InvalidDataException("Missing AVC header.");
        if (header.Length < 12) throw new InvalidDataException("Truncated AVC header.");
        byte[] expected = header.ToArray();
        header[0] = 0x7f;
        if (!encoder.ReadSequenceHeader()!.SequenceEqual(expected)) throw new InvalidDataException("Header memory was shared with the caller.");
        encoder.RequestKeyFrame();
        var packet = encoder.Encode(Pixels(width, height), time, 333333).Single();
        if (packet.Timestamp != time || packet.DecodeTimestamp != time || packet.IsKeyFrame != true ||
            !Headers(packet.Data).SequenceEqual(expected))
            throw new InvalidDataException("Upfront SPS/PPS differed from the first live IDR or changed its timing.");
    }

    private static byte[] Headers(byte[] frame)
    {
        // Native packet output uses four-byte Annex B prefixes. Keep only SPS and PPS.
        var starts = Enumerable.Range(0, Math.Max(0, frame.Length - 3))
            .Where(i => frame[i] == 0 && frame[i + 1] == 0 && frame[i + 2] == 0 && frame[i + 3] == 1).ToArray();
        var output = new List<byte>();
        for (int n = 0; n < starts.Length; n++)
        {
            int start = starts[n], end = n + 1 < starts.Length ? starts[n + 1] : frame.Length;
            if ((frame[start + 4] & 31) is 7 or 8) output.AddRange(frame[start..end]);
        }
        return output.ToArray();
    }
}
