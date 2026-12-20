namespace HaishinKit.Streaming.WebRtc;

/// <summary>Optional feedback-driven control of a WHIP video encoder's target bitrate.</summary>
public static class RtcVideoBitrateAdaptation
{
    /// <summary>Applies fresh receiver estimates, capped at the configured video bitrate.</summary>
    /// <remarks>Run once per publication and cancel when it ends. Typically read WHIP
    /// statistics without resetting their interval. The initial encoder target is assumed to
    /// equal <paramref name="configuredVideoBitrate"/>. The apply delegate must dispatch to
    /// the encoder's owning thread if required and return true only when the target is accepted.
    /// A stale or missing estimate leaves the last accepted target unchanged.
    /// The callback is never invoked concurrently by one adaptation loop.</remarks>
    public static async Task RunAsync(Func<ConnectionStatistics?> readStatistics, int configuredVideoBitrate,
        Func<int, CancellationToken, ValueTask<bool>> applyVideoTarget,
        TimeSpan? interval = null, TimeSpan? maximumEstimateAge = null, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(readStatistics);
        ArgumentNullException.ThrowIfNull(applyVideoTarget);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(configuredVideoBitrate);
        var period = interval ?? ReceiverBitrateEstimate.DefaultInterval;
        var freshness = maximumEstimateAge ?? ReceiverBitrateEstimate.DefaultEstimateAge;
        ArgumentOutOfRangeException.ThrowIfLessThan(period, TimeSpan.FromMilliseconds(1), nameof(interval));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(freshness, TimeSpan.Zero, nameof(maximumEstimateAge));

        using var timer = new PeriodicTimer(period);
        int applied = configuredVideoBitrate;
        do
        {
            cancellation.ThrowIfCancellationRequested();
            if (ReceiverBitrateEstimate.SelectTarget(readStatistics(), configuredVideoBitrate, freshness) is int target)
            {
                cancellation.ThrowIfCancellationRequested();
                if (target != applied && await applyVideoTarget(target, cancellation).ConfigureAwait(false))
                    applied = target;
            }
        }
        while (await timer.WaitForNextTickAsync(cancellation).ConfigureAwait(false));
    }
}
