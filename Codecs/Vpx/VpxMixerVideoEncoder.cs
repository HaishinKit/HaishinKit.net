using HaishinKit.Streaming;

namespace HaishinKit.Codecs.Vpx;

internal sealed class VpxMixerVideoEncoder : IVideoEncoder, IBufferedVideoEncoder, IEncoderTargetBitrate
{
    private readonly Vp9Encoder encoder;
    private readonly int maxKilobits;
    private readonly bool vp9;
    private bool drained;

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

    private Vp9Encoder Active
    {
        get
        {
            ObjectDisposedException.ThrowIf(encoder.IsDisposed, this);
            if (drained) throw new InvalidOperationException("The libvpx encoder has been drained.");
            return encoder;
        }
    }

    // Profile 0, unspecified level, 8-bit 4:2:0 limited range, BT.601 matrix.
    public byte[]? ReadSequenceHeader()
    {
        ObjectDisposedException.ThrowIf(encoder.IsDisposed, this);
        return vp9 ? [0, 0, 0x82, 2, 2, 6, 0, 0] : null;
    }

    public IReadOnlyList<EncodedSample> Encode(ReadOnlySpan<byte> nv12, long time, long duration) =>
        Active.Encode(nv12, time, duration);

    public void EncodeInto(ReadOnlySpan<byte> nv12, long time, long duration, ref EncodedPacketWriter writer) =>
        Active.EncodeInto(nv12, time, duration, ref writer);

    // The realtime libvpx configuration emits without lookahead.
    public IReadOnlyList<EncodedSample> Drain()
    {
        ObjectDisposedException.ThrowIf(encoder.IsDisposed, this);
        drained = true;
        return [];
    }

    public int SetTargetBitrate(int bitrate) => Active.SetTargetBitrate(Kilobits(bitrate));

    public int TargetBitrate => encoder.GetTargetBitrate();

    public void RequestKeyFrame() => Active.RequestKeyFrame();

    public void Dispose() => encoder.Dispose();

    private int Kilobits(int bitrate)
    {
        if (bitrate < 1000)
            throw new NotSupportedException("libvpx requires a target of at least 1 kbps.");
        return Math.Min(bitrate / 1000, maxKilobits);
    }
}
