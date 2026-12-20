namespace HaishinKit.Streaming;

internal static class ReceiverBitrateEstimate
{
    internal static readonly TimeSpan DefaultInterval = TimeSpan.FromSeconds(1);
    internal static readonly TimeSpan DefaultEstimateAge = TimeSpan.FromSeconds(3);

    internal static int? SelectTarget(ConnectionStatistics? snapshot, int ceiling, TimeSpan freshness) =>
        snapshot is { ReceiverEstimatedBitrate: > 0 and long estimate, ReceiverEstimateAge: TimeSpan age } &&
        age >= TimeSpan.Zero && age <= freshness ? (int)Math.Min(ceiling, estimate) : null;
}
