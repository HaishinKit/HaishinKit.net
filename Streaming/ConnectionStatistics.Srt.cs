using HaishinKit.Streaming.Srt;

namespace HaishinKit.Streaming;

public sealed partial record ConnectionStatistics
{
    /// <summary>Identifies SRT connections while a native sample is unavailable.</summary>
    public bool IsSrt { get; init; }

    /// <summary>Native SRT transport counters, null when there is no available sample.</summary>
    public SrtConnectionStatistics? Srt { get; init; }
}
