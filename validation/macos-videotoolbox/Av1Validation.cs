using HaishinKit.Codecs;
using HaishinKit.Codecs.VideoToolbox;
using static Av1GpuPlayback;
using HaishinKit.Mixer.Video;
using HaishinKit.Streaming;

internal static class Av1Validation
{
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
