using HaishinKit.Streaming;

namespace HaishinKit.Mixer;

/// <summary>Measures the encoded output of one mixer encoder.</summary>
public sealed record MixerEncodingStatistics(int VideoBitrate, int AudioBitrate, MediaTraffic Total,
    MediaTraffic Interval, TimeSpan IntervalDuration)
{
    /// <summary>Identifies the actual video encoder instance within this SDK assembly load context, when known.</summary>
    public long? VideoGeneration { get; init; }

    /// <summary>Identifies the actual audio encoder instance within this SDK assembly load context, when known.</summary>
    public long? AudioGeneration { get; init; }

    /// <summary>The current video encoder target in bits per second, when known.</summary>
    public int? EncoderVideoTargetBitrate { get; init; }
}

/// <summary>Capture, encoder, and transport snapshots from a managed mixer pipeline.</summary>
public sealed record MixerOutputStatistics(IReadOnlyList<MixerTrackCaptureStatistics> Capture,
    MixerEncodingStatistics Encoding, ConnectionStatistics? Connection);
