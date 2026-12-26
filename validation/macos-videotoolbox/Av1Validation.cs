using HaishinKit.Codecs;
using HaishinKit.Codecs.VideoToolbox;
using static Av1GpuPlayback;
using HaishinKit.Mixer.Video;
using HaishinKit.Streaming;

internal static class Av1Validation
{
    // Run with av1-auxiliary-stub.c to check native calls independently of hardware support.
    internal static void Auxiliary()
    {
        foreach (bool hlg in new[] { false, true })
        {
            var frames = new List<long>();
            using var decoder = new VideoToolboxAv1Decoder((_, pts, _) => frames.Add(pts.Ticks), hlg, requireHardware: true);
            byte[] packet = hlg ? Hlg : Sdr;
            int start = hlg ? 17 : 14;
            void Push(ReadOnlySpan<byte> data, long pts = 0) =>
                decoder.Push(data, TimeSpan.FromTicks(pts), TimeSpan.FromTicks(pts - 1));
            void Reject(ReadOnlySpan<byte> data)
            {
                try { Push(data); }
                catch (InvalidDataException) { return; }
                throw new IOException("Accepted truncated or oversized AV1 prefix data.");
            }

            Push(packet, 100);
            Push([0x12, 0]);
            Reject([0x2e, 0]);
            Reject([0x2a, 2, 1]);
            Push([0x2e, 0, 1, 0x80]);
            Push(packet.AsSpan(start), 200);
            Push([0x7a, 0]);
            decoder.Drain();
            if (!decoder.UsingHardware || !frames.SequenceEqual([100L, 200L]))
                throw new IOException("Auxiliary AV1 data produced a picture or changed its timing.");

            decoder.Reset();
            // A 65,531-byte padding OBU plus header and three size bytes fills the limit.
            Push([0x7a, 0xfb, 0xff, 3, .. new byte[65531]]);
            Reject([0x12, 0]);
            decoder.Reset();
            Push([0x12, 0]);
            Push(packet.AsSpan(2, start - 2));
            if (decoder.UsingHardware) throw new IOException("Opened AV1 hardware before the picture.");
            Push(packet.AsSpan(start), 300);
            decoder.Drain();
            if (!decoder.UsingHardware || !frames.SequenceEqual([100L, 200L, 300L]))
                throw new IOException("Lost a split AV1 sequence or retained auxiliary data after reset.");

            // A first host picture commits the backend before calling the consumer.
            var failure = new InvalidDataException("Rejected by the playback consumer.");
            using var failing = new VideoToolboxAv1Decoder((_, _, _) => throw failure, hlg);
            try
            {
                failing.Push(packet, TimeSpan.FromTicks(10), TimeSpan.FromTicks(9));
                throw new IOException("Lost the first AV1 callback error.");
            }
            catch (InvalidDataException error) when (error == failure && failing.UsingHardware) { }
        }
        Console.WriteLine("PASS AV1 SDR/HLG auxiliary OBUs, split sequence, bounds, timing, drain and reset.");
    }

    internal static void Run(bool hardware)
    {
        Console.WriteLine($"AV1 hardware capability: {VideoToolboxAv1Decoder.IsHardwareSupported}");
        foreach (bool hlg in new[] { false, true })
        {
            int count = 0;
            using var decoder = new VideoToolboxAv1Decoder((frame, pts, duration) =>
            {
                if (frame.Width != 160 || frame.Height != 96 ||
                    frame.Format != (hlg ? VideoLayerFormat.P010HlgBt2020 : VideoLayerFormat.Nv12Bt601) ||
                    frame.Pixels.Length != 160 * 96 * 3 / (hlg ? 1 : 2) || pts.Ticks != 123 || duration <= TimeSpan.Zero)
                    throw new IOException("Invalid AV1 frame format or timing.");
                count++;
            }, hlg, hardware);
            for (int i = 0; i < 2; ++i)
            {
                byte[] packet = hlg ? Hlg : Sdr;
                // RTMP can prepend configuration OBUs to the first keyframe.
                if (i == 1) packet = [.. packet[2..(hlg ? 17 : 14)], .. packet];
                decoder.Push(packet, TimeSpan.FromTicks(123));
                decoder.Drain();
                if (count != i + 1 || hardware && !decoder.UsingHardware ||
                    !VideoToolboxAv1Decoder.IsHardwareSupported && decoder.UsingHardware)
                    throw new IOException("Unexpected AV1 backend or duplicate output.");
                Console.WriteLine($"PASS AV1 {(hlg ? "HLG" : "SDR")} via {(decoder.UsingHardware ? "hardware" : "libaom")}");
                decoder.Reset();
            }
        }
        if (!VideoToolboxAv1Decoder.IsHardwareSupported)
        {
            try
            {
                using var decoder = new VideoCodecRegistry().CreateDecoder(VideoStreamCodec.Av1, (_, _, _) => {}, "video-toolbox");
                throw new IOException("Unsupported hardware accepted.");
            }
            catch (NotSupportedException) { }
        }
    }
}
