namespace HaishinKit.Streaming;

public enum VideoStreamCodec
{
    H264AnnexB, HevcAnnexB, Vp9, Vp8,

    /// <summary>AV1 low-overhead OBU stream. Enhanced RTMP requires an AV1CodecConfigurationRecord (av1C payload).</summary>
    Av1
}
public enum AudioStreamCodec { AacRaw, Opus }

public sealed record VideoStreamFormat(VideoStreamCodec Codec, int Width, int Height, int FrameRate,
    ReadOnlyMemory<byte> DecoderConfiguration)
{
    /// <summary>Opt in to coded-order timing for AVC or HEVC, with the maximum number of consecutive B frames (1–16).</summary>
    /// <remarks>RTMP uses video DTS when supplied on every picture and otherwise infers it.
    /// SRT uses this setting for PTS-only video. Zero leaves timing under the caller's control.</remarks>
    public int MaxBFrames { get; init; }
}

public sealed record AudioStreamFormat(AudioStreamCodec Codec, int SampleRate, int Channels,
    ReadOnlyMemory<byte> DecoderConfiguration);

public sealed partial record StreamPublishFormat(VideoStreamFormat Video, AudioStreamFormat Audio)
{
    /// <summary>Optional configured video bitrate in bits per second. Zero denotes an unknown target.</summary>
    public int VideoBitrate { get; init; }
    /// <summary>Optional configured audio bitrate in bits per second. Zero denotes an unknown target.</summary>
    public int AudioBitrate { get; init; }
}

/// <summary>An encoded sample on a common media timeline, with an optional distinct decode timestamp.</summary>
public readonly record struct StreamSample(ReadOnlyMemory<byte> Data, TimeSpan PresentationTime, TimeSpan? DecodeTime = null)
{
    /// <summary>Identifier within the media kind. Zero selects the primary video or audio track.</summary>
    public byte TrackId { get; init; }

    /// <summary>Additional nanoseconds (0–99) after the last 100 ns tick of PresentationTime.</summary>
    /// <remarks>Enhanced RTMP preserves this remainder when the peer accepts nanosecond offsets.
    /// Other transports use the TimeSpan values alone. Composition offsets remain whole milliseconds.</remarks>
    public byte NanosecondRemainder
    {
        get;
        init
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, (byte)99);
            field = value;
        }
    }

    /// <summary>Decoded samples per channel to discard at the end of an Opus packet sent over native SRT.</summary>
    public int EndTrimSamples { get; init; }

    /// <summary>Caller-supplied keyframe flag for VP8, VP9 and AV1 publishing.</summary>
    public bool IsKeyFrame { get; init; }
}

/// <summary>Protocol-independent publishing lifecycle for encoded audio and video.</summary>
public interface IStreamSession : IDisposable
{
    /// <summary>Signals a transport failure or completion after the session starts.</summary>
    /// <remarks>Read this property after awaiting <see cref="PublishAsync"/> for the current session.</remarks>
    Task Completion { get; }
    Task PublishAsync(StreamPublishFormat format, CancellationToken cancellation);
    Task<bool> SendVideoAsync(StreamSample sample, CancellationToken cancellation);
    Task SendAudioAsync(StreamSample sample, CancellationToken cancellation);
    Task CloseAsync(CancellationToken cancellation);
}
