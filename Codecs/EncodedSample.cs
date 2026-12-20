namespace HaishinKit.Codecs;

/// <summary>One compressed sample with a timestamp in 100-nanosecond units.</summary>
public sealed record EncodedSample(byte[] Data, long Timestamp)
{
    /// <summary>Whether the sample is a keyframe, or null when the encoder does not report it.</summary>
    public bool? IsKeyFrame { get; init; }
    public long? DecodeTimestamp { get; init; }
}
