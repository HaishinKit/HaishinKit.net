using HaishinKit.Codecs;
using HaishinKit.Codecs.Aom;
using HaishinKit.Mixer.Screens;
using HaishinKit.Mixer.Video;
using HaishinKit.Streaming;
using System.Reflection;

internal static class Av1SdrCheck
{
    internal static void Run(bool compareHkaom)
    {
        var provider = OperatingSystem.IsWindows() ? "libaom" :
            OperatingSystem.IsMacOS() ? "macos-software" : "linux-software";
        Check(provider, output => new VideoCodecRegistry().CreateDecoder(VideoStreamCodec.Av1, output, provider));
#if !WINDOWS
        // The regular Unix hkaom build exports only HLG. With the full bridge,
        // exercise the Windows SDR adapter against the same pictures on Unix.
        if (compareHkaom)
        {
            var adapter = typeof(AomHlgDecoder).Assembly.GetType("HaishinKit.Codecs.Aom.AomSdrDecoder", true)!;
            IVideoDecoder Create(VideoDecoderOutput output) => (IVideoDecoder)Activator.CreateInstance(adapter, [output])!;
            Check("hkaom", Create);
            SoftwareTimingCheck.CheckAv1Sdr("hkaom", Create);
        }
        CheckPortableLayout();
#endif
    }

    static void Check(string name, Func<VideoDecoderOutput, IVideoDecoder> create)
    {
        // A lossless aomenc 4x4 frame with distinct Y and UV samples. Vary just the
        // sequence dimensions, retaining the same 4x4 coded block and 2x2 chroma.
        var block = Convert.FromBase64String("MhwQAAAAQNZ3T2bbavnivm3xFZnop+A3vueyf9b0");
        var frames = new List<(ScreenFrame Frame, long Pts, long Duration)>();
        using var decoder = create((frame, pts, duration) => frames.Add((frame, pts.Ticks, duration.Ticks)));
        long ticks = 123_456, expectedDuration = 333_333;
        void Picture(string label, byte[] packet, ReadOnlySpan<byte> expected)
        {
            decoder.Push(packet, TimeSpan.FromTicks(ticks), TimeSpan.Zero);
            if (frames.Count != 1 || frames[0].Pts != ticks || frames[0].Duration != expectedDuration)
                throw new IOException($"{name} {label}: unexpected AV1 output count or timestamps.");
            var frame = frames[0].Frame;
            if (frame.Width != 4 || frame.Height != 4 || frame.Format != VideoLayerFormat.Nv12Bt601 ||
                !frame.Pixels.Span.SequenceEqual(expected))
                throw new IOException($"{name} {label}: unexpected NV12 output {Convert.ToHexString(frame.Pixels.Span)}.");
            frames.Clear();
            expectedDuration = 400_000;
            ticks += expectedDuration;
        }

        foreach (int w in new[] { 3, 4 })
        foreach (int h in new[] { 3, 4 })
        {
            byte dimensions = (byte)(0x41 | (w - 1) << 4 | (h - 1) << 2);
            var luma = new byte[16];
            for (int y = 0; y < 4; y++)
            for (int x = 0; x < 4; x++)
                luma[4 * y + x] = (byte)(64 + 16 * Math.Min(y, h - 1) + Math.Min(x, w - 1));
            Picture($"{w}x{h}", [0x12, 0, 0x0a, 5, 0x18, 4, dimensions, 0xb0, 8, .. block],
                [.. luma, 80, 160, 81, 161, 82, 162, 83, 163]);
        }
        byte[] odd = [0x12, 0, 0x0a, 8, 0x18, 4, 0x69, 0xb2, 4, 4, 3, 8, .. block];
        Picture("3x3 full-range BT.709", odd,
            [72, 73, 74, 74, 86, 87, 87, 87, 100, 101, 102, 102, 100, 101, 102, 102, 83, 160, 84, 159, 85, 160, 86, 161]);
        decoder.Drain();
        if (frames.Count != 0) throw new IOException($"{name}: duplicate picture on drain.");

        void Reject(byte[] packet)
        {
            decoder.Reset();
            try { decoder.Push(packet, TimeSpan.Zero); }
            catch (NotSupportedException) when (frames.Count == 0) { return; }
            throw new IOException($"{name}: accepted unsupported AV1 color or bit depth.");
        }
        Reject([0x12, 0, 0x0a, 8, 0x18, 4, 0x69, 0xb2, 4, 4, 0x13, 8, .. block]); // BT.2020
        Reject(Convert.FromBase64String("EgAKDQAAAAO0/fNr5UJEgkEyFhAAgSAAAIAAILRKKB8aw8v6fX2/sI4=")); // Main10 HLG
        Console.WriteLine($"PASS {name} AV1 SDR edges, chroma, color, timestamps and format checks.");
        PlaybackPictureReuseCheck.Run($"{name} AV1", create, SoftwareTimingCheck.Av1Sdr, odd);
    }

#if !WINDOWS
    static void CheckPortableLayout()
    {
        // Check the guards before invalid native strides can reach the plane copy.
        void Expect(VideoStreamCodec codec, int width, int height, int y, int u, int v, bool valid, bool hlg = false)
        {
            var owner = codec == VideoStreamCodec.Av1 ? typeof(AomHlgDecoder) : typeof(De265Codec);
            var type = owner.Assembly.GetType($"{owner.Namespace}.LinuxVideo+Decoder", true)!;
            var supports = type.GetMethod("SupportsLayout", BindingFlags.NonPublic | BindingFlags.Static)!;
            if (!valid.Equals(supports.Invoke(null, [codec, hlg, width, height, y, u, v])))
                throw new IOException($"Unexpected {codec} layout result for {width}x{height}, strides {y}/{u}/{v}, HLG={hlg}.");
        }

        const VideoStreamCodec av1 = VideoStreamCodec.Av1, hevc = VideoStreamCodec.HevcAnnexB;
        Expect(av1, 3, 3, 3, 2, 2, valid: true);
        Expect(av1, 3, 3, 2, 2, 2, valid: false);
        Expect(av1, 3, 3, 3, 1, 2, valid: false);
        Expect(av1, 3, 3, 3, 2, 1, valid: false);
        Expect(av1, 1, 3, 1, 1, 1, valid: false);
        Expect(av1, 3, 8193, 3, 2, 2, valid: false);
        Expect(av1, 8191, 8192, 8191, 4096, 4096, valid: true);
        Expect(hevc, 3, 4, 4, 2, 2, valid: false);
        Expect(hevc, 4, 4, 4, 2, 2, valid: true);
        Expect(hevc, 4, 3, 8, 4, 4, valid: false, hlg: true);
        Expect(hevc, 4, 4, 8, 3, 4, valid: false, hlg: true);
        Expect(hevc, 4, 4, 8, 4, 4, valid: true, hlg: true);
        Console.WriteLine("PASS portable AV1 and HEVC SDR/HLG size and stride guards.");
    }
#endif
}
