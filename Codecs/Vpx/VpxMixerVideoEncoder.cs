using HaishinKit.Streaming;

namespace HaishinKit.Codecs.Vpx;

internal sealed class VpxMixerVideoEncoder : IVideoEncoder, IBufferedVideoEncoder, IEncoderTargetBitrate
{
    private readonly Vp9Encoder encoder;
    private readonly int maxKilobits;
    private readonly bool vp9;

    public VpxMixerVideoEncoder(VideoStreamCodec codec, int width, int height, int frameRate, int bitrate)
    {
        Vp9Encoder.RequireFeedbackSupport();
        bool vp8 = codec == VideoStreamCodec.Vp8;
        vp9 = !vp8;
        // VP8 caps its internal rate to the raw bitrate without updating the public codec config.
        // Its initial rate estimate is 30 fps with the bridge's high-resolution timebase.
        maxKilobits = vp8 ? (int)Int128.Min((Int128)width * height * 24 * Math.Min(frameRate, 30) / 1000, 1_000_000)
            : 1_000_000;
        if (maxKilobits < 1)
            throw new NotSupportedException("The configured VP8 geometry and frame rate cannot encode at 1 kbps.");
        encoder = new(width, height, frameRate, Kilobits(bitrate), vp8);
    }

    // Profile 0, unspecified level, 8-bit 4:2:0 limited range, BT.601 matrix.
    public byte[]? ReadSequenceHeader() => vp9 ? [0, 0, 0x82, 2, 2, 6, 0, 0] : null;

    public IReadOnlyList<EncodedSample> Encode(ReadOnlySpan<byte> nv12, long time, long duration) =>
        encoder.Encode(nv12, time, duration);

    public void EncodeInto(ReadOnlySpan<byte> nv12, long time, long duration, ref EncodedPacketWriter writer) =>
        encoder.EncodeInto(nv12, time, duration, ref writer);

    // The realtime libvpx configuration emits without lookahead.
    public IReadOnlyList<EncodedSample> Drain() => [];

    public int SetTargetBitrate(int bitrate) => encoder.SetTargetBitrate(Kilobits(bitrate));

    public int TargetBitrate => encoder.GetTargetBitrate();

    public void RequestKeyFrame() => encoder.RequestKeyFrame();

    public void Dispose() => encoder.Dispose();

    private int Kilobits(int bitrate)
    {
        if (bitrate < 1000)
            throw new NotSupportedException("libvpx requires a target of at least 1 kbps.");
        return Math.Min(bitrate / 1000, maxKilobits);
    }
}
