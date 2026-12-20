using System.Runtime.CompilerServices;
using System.Text.Json;

namespace HaishinKit.Streaming;

/// <summary>A recorded lifecycle observation on the recording-relative timeline.</summary>
public sealed record StreamSessionRecordedEvent(DateTimeOffset At, TimeSpan Elapsed, long? Attempt,
    string Kind, string? State, string? ErrorType);

/// <summary>A measured send rate in bits per second for one attempt.</summary>
public sealed record StreamSessionRatePoint(TimeSpan Elapsed, long Attempt, double SendBitrate);

public sealed partial class StreamSessionArchive
{
    /// <summary>Returns the most recent matching lifecycle events in chronological order.</summary>
    /// <param name="id">The recording identifier.</param>
    /// <param name="limit">The maximum number of events to return, from 1 to 10,000.</param>
    /// <param name="attempt">A connection attempt number, or null for all recorded events.</param>
    /// <param name="cancellation">Cancels reading the archive.</param>
    public async Task<IReadOnlyList<StreamSessionRecordedEvent>> GetEventsAsync(Guid id, int limit = 100,
        long? attempt = null, CancellationToken cancellation = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, 10_000);
        ValidateAttemptFilter(attempt);

        var events = new PriorityQueue<StreamSessionRecordedEvent, (TimeSpan Elapsed, long Sequence)>();
        long sequence = 0;
        await foreach (var row in ReadRowsAsync(id, cancellation).ConfigureAwait(false))
        {
            if (row.Entry.GetProperty("Type").GetString() != "lifecycle")
                continue;
            long? entryAttempt = ReadAttempt(row.Entry);
            if (attempt is not null && entryAttempt != attempt)
                continue;

            string kind = row.Entry.GetProperty("Kind").GetString()
                ?? throw new JsonException("The recorded lifecycle event has no kind.");
            var entry = new StreamSessionRecordedEvent(row.At, row.Elapsed, entryAttempt, kind,
                row.Entry.TryGetProperty("State", out var state) ? state.GetString() : null,
                row.Entry.TryGetProperty("Error", out var error) ? error.GetString() : null);
            var priority = (row.Elapsed, sequence++);
            if (events.Count == limit)
                events.EnqueueDequeue(entry, priority);
            else
                events.Enqueue(entry, priority);
        }

        var result = new StreamSessionRecordedEvent[events.Count];
        for (int i = 0; i < result.Length; i++)
            result[i] = events.Dequeue();
        return Array.AsReadOnly(result);
    }

    /// <summary>Streams the identified samples that contribute to the send rate summary.</summary>
    /// <remarks>Points follow archive order. The elapsed time is relative to the start of the
    /// recording. Missing rates and samples without attempt IDs are omitted.</remarks>
    public async IAsyncEnumerable<StreamSessionRatePoint> ReadSendRatePointsAsync(Guid id, long? attempt = null,
        [EnumeratorCancellation] CancellationToken cancellation = default)
    {
        ValidateAttemptFilter(attempt);
        var attempts = new Dictionary<long, AttemptAccumulator>();
        await foreach (var row in ReadRowsAsync(id, cancellation).ConfigureAwait(false))
        {
            if (row.Entry.GetProperty("Type").GetString() != "statistics" ||
                ReadAttempt(row.Entry) is not long number || (attempt is not null && number != attempt))
                continue;

            if (!attempts.TryGetValue(number, out var accumulator))
            {
                accumulator = new AttemptAccumulator(number, row.Elapsed);
                attempts.Add(number, accumulator);
            }

            if (accumulator.AddSample(row.Elapsed, ReadSentBytes(row.Entry)) is double rate)
                yield return new(row.Elapsed, number, rate);
        }
    }

    /// <summary>Returns peak send rates from consecutive buckets within each attempt.</summary>
    /// <remarks>The bucket size is computed over all matching rate points. Buckets restart at
    /// attempt boundaries, so the returned count can exceed the target with multiple attempts.
    /// This reads the completed recording twice and does not hold the raw series in memory.</remarks>
    public async Task<IReadOnlyList<StreamSessionRatePoint>> GetSendRateGraphAsync(Guid id, int targetPointCount = 240,
        long? attempt = null, CancellationToken cancellation = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(targetPointCount);
        ValidateAttemptFilter(attempt);

        long count = 0;
        await foreach (var _ in ReadSendRatePointsAsync(id, attempt, cancellation).ConfigureAwait(false))
            count++;
        if (count == 0)
            return [];

        long bucketSize = (count - 1) / targetPointCount + 1;
        var byAttempt = new Dictionary<long, RateBuckets>();
        var ordered = new List<RateBuckets>();
        await foreach (var point in ReadSendRatePointsAsync(id, attempt, cancellation).ConfigureAwait(false))
        {
            if (!byAttempt.TryGetValue(point.Attempt, out var buckets))
            {
                buckets = new RateBuckets(bucketSize);
                byAttempt.Add(point.Attempt, buckets);
                ordered.Add(buckets);
            }
            buckets.Add(point);
        }
        return Array.AsReadOnly(ordered.SelectMany(buckets => buckets.Finish()).ToArray());
    }

    private sealed class RateBuckets(long bucketSize)
    {
        private readonly List<StreamSessionRatePoint> points = [];
        private StreamSessionRatePoint? peak;
        private long count;

        public void Add(StreamSessionRatePoint point)
        {
            if (peak is null || point.SendBitrate > peak.SendBitrate)
                peak = point;
            if (++count < bucketSize)
                return;

            points.Add(peak);
            peak = null;
            count = 0;
        }

        public IReadOnlyList<StreamSessionRatePoint> Finish()
        {
            if (peak is not null)
                points.Add(peak);
            return points;
        }
    }

    private static void ValidateAttemptFilter(long? attempt)
    {
        if (attempt is long number && number <= 0)
            throw new ArgumentOutOfRangeException(nameof(attempt));
    }
}
