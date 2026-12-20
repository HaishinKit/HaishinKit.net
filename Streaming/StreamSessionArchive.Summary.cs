using System.Text.Json;

namespace HaishinKit.Streaming;

/// <summary>Aggregates the samples and lifecycle observations for one connection attempt.</summary>
/// <remarks>A null attempt represents older samples without an attempt identifier.</remarks>
public sealed record StreamSessionAttemptSummary(long? Attempt, TimeSpan Start, TimeSpan Duration,
    long SampleCount, long EventCount, double? AverageSendBitrate, double? PeakSendBitrate,
    bool Closed, string? ErrorType);

/// <summary>Aggregates a single archive (one recording may span connection attempts).</summary>
public sealed record StreamSessionRecordingSummary(Guid Id, DateTimeOffset? StartedAt, TimeSpan Duration,
    long SampleCount, double? AverageSendBitrate, double? PeakSendBitrate,
    IReadOnlyList<StreamSessionAttemptSummary> Attempts)
{
    /// <summary>Whether the recording reached its configured byte limit.</summary>
    public bool Limited { get; init; }

    /// <summary>Whether a recording with an event reserve ran out of space for lifecycle events.</summary>
    public bool LifecycleEventsLimited { get; init; }
}

public sealed partial class StreamSessionArchive
{
    /// <summary>Reads one recording and summarizes its identified connection attempts.</summary>
    /// <remarks>Rates are bits per second. The average is the arithmetic mean of valid rates.
    /// Rates use consecutive samples of the same attempt, with an initial native SRT rate when available. Unidentified samples contribute
    /// to the sample count but are not combined into a rate across possibly different attempts.</remarks>
    public async Task<StreamSessionRecordingSummary> GetSummaryAsync(Guid id, CancellationToken cancellation = default)
    {
        const long unidentified = 0;
        var attempts = new Dictionary<long, AttemptAccumulator>();
        DateTimeOffset? started = null;
        TimeSpan duration = TimeSpan.Zero;
        long samples = 0;
        bool limited = false;
        bool lifecycleEventsLimited = false;
        await foreach (var row in ReadRowsAsync(id, cancellation).ConfigureAwait(false))
        {
            string? type = row.Entry.GetProperty("Type").GetString();
            if (type == "recording_end" && row.Entry.TryGetProperty("StartedAt", out var recordingStart))
            {
                started = recordingStart.GetDateTimeOffset();
                limited = row.Entry.TryGetProperty("Limited", out var flag) && flag.ValueKind == JsonValueKind.True;
                lifecycleEventsLimited = row.Entry.TryGetProperty("LifecycleEventsLimited", out var eventsFlag) &&
                    eventsFlag.ValueKind == JsonValueKind.True;
            }
            else
                started ??= row.At - row.Elapsed;
            if (row.Elapsed > duration)
                duration = row.Elapsed;
            if (type is not ("statistics" or "lifecycle"))
                continue;

            long? attempt = ReadAttempt(row.Entry);
            long key = attempt ?? unidentified;
            if (!attempts.TryGetValue(key, out var summary))
            {
                summary = new AttemptAccumulator(attempt, row.Elapsed);
                attempts.Add(key, summary);
            }
            summary.Include(row.Elapsed);

            if (type == "lifecycle")
            {
                summary.EventCount++;
                if (row.Entry.TryGetProperty("Kind", out var kind) && kind.GetString() == "SessionClosed")
                {
                    summary.Closed = true;
                    summary.ErrorType = row.Entry.TryGetProperty("Error", out var error) ? error.GetString() : null;
                }
            }
            else
            {
                samples++;
                summary.AddSample(row.Elapsed, ReadSentBytes(row.Entry));
            }
        }

        long rateCount = attempts.Values.Sum(item => item.RateCount);
        double rateSum = attempts.Values.Sum(item => item.RateSum);
        double? peak = attempts.Values.Select(item => item.Peak).Max();
        var results = attempts.Values.OrderBy(item => item.Start).ThenBy(item => item.Attempt)
            .Select(item => item.ToSummary()).ToArray();
        return new(id, started, duration, samples, rateCount > 0 ? rateSum / rateCount : null, peak,
            Array.AsReadOnly(results)) { Limited = limited, LifecycleEventsLimited = lifecycleEventsLimited };
    }

    private static long? ReadAttempt(JsonElement entry) =>
        entry.TryGetProperty("Attempt", out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt64(out long attempt) && attempt > 0 ? attempt : null;

    private static SendCounter? ReadSentBytes(JsonElement entry)
    {
        var connection = entry.GetProperty("Statistics").Deserialize<ConnectionStatistics>()
            ?? throw new JsonException("The recording has an empty statistics sample.");
        if (connection.IsSrt || connection.Srt is not null)
            return connection.Srt is { } srt ? new SendCounter(srt.Total.BytesSent, true,
                srt.IntervalDuration > TimeSpan.Zero ? srt.SendMegabitsPerSecond * 1_000_000 : null) : null;
        if (connection.TransportBytesSent is >= 0 and long transportBytes)
            return new((ulong)transportBytes, true);
        if (entry.TryGetProperty("Mode", out var mode) && mode.GetString() == nameof(StreamSessionMode.Publish) &&
            connection.Total.AudioBytes >= 0 && connection.Total.VideoBytes >= 0)
            return new((ulong)connection.Total.AudioBytes + (ulong)connection.Total.VideoBytes, false);
        return null;
    }

    private readonly record struct SendCounter(ulong Bytes, bool Transport, double? NativeRate = null);

    private sealed class AttemptAccumulator(long? attempt, TimeSpan first)
    {
        private (TimeSpan Elapsed, ulong Bytes, bool Transport)? previous;
        private TimeSpan end = first;
        public long? Attempt { get; } = attempt;
        public TimeSpan Start { get; private set; } = first;
        private long SampleCount { get; set; }
        public long EventCount { get; set; }
        public long RateCount { get; private set; }
        public double RateSum { get; private set; }
        public double? Peak { get; private set; }
        public bool Closed { get; set; }
        public string? ErrorType { get; set; }

        public void Include(TimeSpan elapsed)
        {
            if (elapsed < Start)
                Start = elapsed;
            if (elapsed > end)
                end = elapsed;
        }

        public double? AddSample(TimeSpan elapsed, SendCounter? sent)
        {
            SampleCount++;
            if (Attempt is null || sent is not { } counter)
            {
                previous = null;
                return null;
            }
            double? rate = null;
            if (previous is { } baseline && baseline.Transport == counter.Transport &&
                elapsed > baseline.Elapsed && counter.Bytes >= baseline.Bytes)
            {
                double seconds = (elapsed - baseline.Elapsed).TotalSeconds;
                double bits = (counter.Bytes - baseline.Bytes) * 8d;
                rate = bits / seconds;
            }
            else if (SampleCount == 1 && counter.NativeRate is double nativeRate && double.IsFinite(nativeRate) && nativeRate >= 0)
            {
                rate = nativeRate;
            }
            previous = (elapsed, counter.Bytes, counter.Transport);
            if (rate is double measured)
                AddRate(measured);
            return rate;
        }

        private void AddRate(double rate)
        {
            RateCount++;
            RateSum += rate;
            Peak = Math.Max(Peak ?? 0, rate);
        }

        public StreamSessionAttemptSummary ToSummary() => new(Attempt, Start, end - Start, SampleCount, EventCount,
            RateCount > 0 ? RateSum / RateCount : null, Peak, Closed, ErrorType);
    }
}
