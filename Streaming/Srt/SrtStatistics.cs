namespace HaishinKit.Streaming.Srt;

internal static class SrtStatistics
{
    internal static ConnectionStatistics Read(SrtSocket? socket, bool resetInterval)
    {
        var srt = socket?.GetStatistics(resetInterval);
        return new(default, default, srt?.IntervalDuration ?? TimeSpan.Zero) { IsSrt = true, Srt = srt };
    }
}
