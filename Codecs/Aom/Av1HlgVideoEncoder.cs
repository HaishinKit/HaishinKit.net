using HaishinKit.Streaming;

namespace HaishinKit.Codecs.Aom;

/// <summary>Encodes packed limited-range BT.2020 HLG P010 as Main10 AV1 with libaom.</summary>
/// <remarks>Call methods serially. The dimensions must be even. Requires an HLG-capable hkaom bridge.</remarks>
public sealed class Av1HlgVideoEncoder : IDisposable
{
    private readonly Av1MixerVideoEncoder encoder;
    private readonly int width;
    private readonly int height;
    private readonly int frameRate;

    public Av1HlgVideoEncoder(int width, int height, int frameRate, int bitrate, uint? keyframeIntervalFrames = null)
    {
        this.width = width;
        this.height = height;
        this.frameRate = frameRate;
        encoder = new(width, height, frameRate, bitrate, keyframeIntervalFrames, hlg: true);
    }

    /// <summary>Encodes one P010 frame. Timestamp and duration are in 100-nanosecond units.</summary>
    public IReadOnlyList<EncodedSample> Encode(ReadOnlySpan<byte> p010, long timestamp, long duration) =>
        encoder.Encode(p010, timestamp, duration);

    internal void EncodeInto(ReadOnlySpan<byte> p010, long timestamp, long duration, ref EncodedPacketWriter writer) =>
        encoder.EncodeInto(p010, timestamp, duration, ref writer);

    internal IReadOnlyList<EncodedSample> Drain() => encoder.Drain();

    internal int TargetBitrate => encoder.TargetBitrate;

    /// <summary>Requests a keyframe for the next P010 input. Requires an updated hkaom bridge.</summary>
    public void RequestKeyFrame() => encoder.RequestKeyFrame();

    /// <summary>Changes the bitrate in bits per second and returns the applied whole-kbps target in bits per second.</summary>
    public int SetTargetBitrate(int bitrate) => encoder.SetTargetBitrate(bitrate);

    /// <summary>Creates an Enhanced RTMP publish format from the first keyframe emitted by this encoder.</summary>
    public VideoStreamFormat GetRtmpVideoFormat(EncodedSample firstKeyFrame)
    {
        ArgumentNullException.ThrowIfNull(firstKeyFrame);
        if (firstKeyFrame.IsKeyFrame != true)
            throw new ArgumentException("Expected an AV1 keyframe.", nameof(firstKeyFrame));
        return new(VideoStreamCodec.Av1, width, height, frameRate,
            Av1Configuration.FromKeyFrame(firstKeyFrame.Data, highBitDepth: true));
    }

    public void Dispose() => encoder.Dispose();
}
