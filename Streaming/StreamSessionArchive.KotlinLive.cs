using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace HaishinKit.Streaming;

/// <summary>A live Kotlin SQLite recording. Await Completion to observe file creation or write failures.</summary>
public sealed class KotlinSqliteRecordingHandle
{
    internal KotlinSqliteRecordingHandle(Guid id, Task<KotlinSqliteRecordingResult> completion) =>
        (Id, Completion) = (id, completion);

    /// <summary>Allocated file name without the .sqlite extension, in hyphenated UUID format.</summary>
    public Guid Id { get; }

    /// <summary>Completes after finalizing and closing the file, including when the payload limit stops recording.</summary>
    public Task<KotlinSqliteRecordingResult> Completion { get; }
}

/// <summary>Identifies a finalized file and reports whether the JSON payload reached its byte budget.</summary>
public readonly record struct KotlinSqliteRecordingResult(Guid Id, bool Limited);

public sealed partial class StreamSessionArchive
{
    /// <summary>Records directly to a live-readable Kotlin v1 SQLite database until cancellation.</summary>
    /// <remarks>Attach before connecting and use one recorder per session. A UUID-named .sqlite file
    /// appears in the supplied directory after the initial transaction and is readable while recording.
    /// The recorder commits the timeline and its summary together at each interval. Cancel to drain
    /// observed lifecycle events and finalize the file, returning its UUID. On a write failure the last
    /// committed state remains readable as interrupted. The byte budget limits stored JSON payload,
    /// excluding SQLite overhead. Recording stops adding rows at the limit, reserves space for a limit
    /// event and the footer, and remains active until cancellation. This API does not prune files.
    /// SQLite uses WAL while recording. A live reader can retain the WAL after recording ends.
    /// Close readers and checkpoint the database before copying a single .sqlite file.
    /// Existing JSONL archives and their retention policy are independent.</remarks>
    public static async Task<Guid> RecordKotlinSqliteAsync(StreamSession session, string directory,
        KotlinRecordingMetadata metadata, TimeSpan? interval = null, long maximumPayloadBytes = 8 * 1024 * 1024,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        var period = ValidateKotlinRecorder(directory, metadata, interval, maximumPayloadBytes, cancellation);
        var result = await RecordKotlinSqliteCoreAsync(Guid.NewGuid(), directory, metadata, maximumPayloadBytes,
            (sink, started) => StreamSessionRecorder.RecordAsync(session, sink, period, resetInterval: true,
                cancellation, started), cancellation).ConfigureAwait(false);
        return result.Id;
    }

    /// <summary>Records statistics from an active publisher directly to Kotlin v1 SQLite.</summary>
    /// <remarks>Supply interval-normalized publishing snapshots. The callback runs serially, once
    /// synchronously at startup and then at each sampling interval. Return null only when the publisher has ended
    /// or is unavailable at startup. If the first call returns null, no file is created. After the
    /// first sample, null records a disconnection and finishes the file. Cancellation finishes the
    /// file without assuming the publisher disconnected. Callback or write failures leave any
    /// committed recording readable as interrupted. Samples use an observed positive video encoder target
    /// when available and otherwise use the recording metadata target. Storage limits and WAL behavior are
    /// the same as for the session overload.</remarks>
    public static async Task<Guid?> RecordKotlinSqliteAsync(Func<StreamSessionStatisticsSnapshot?> snapshot,
        string directory, KotlinRecordingMetadata metadata, TimeSpan? interval = null,
        long maximumPayloadBytes = 8 * 1024 * 1024, CancellationToken cancellation = default)
    {
        var handle = StartPublishingRecording(snapshot, directory, metadata, interval, maximumPayloadBytes,
            cancellation, finishAtLimit: false);
        return handle is null ? null : (await handle.Completion.ConfigureAwait(false)).Id;
    }

    /// <summary>Starts a publisher log with an immediately available ID and automatic completion at the payload limit.</summary>
    /// <remarks>Validation, cancellation checks and the first snapshot callback run synchronously and can
    /// throw before a handle is returned. A null first snapshot returns null and creates no file.
    /// The ID is allocated before setup and does not guarantee a file exists. Await the handle's
    /// Completion to observe setup, write and subsequent callback failures. Callbacks run serially.
    /// A later null snapshot records a disconnect. Cancel the supplied token to finish an active log
    /// without disconnecting the publisher. The recorder also finishes automatically when the byte
    /// budget prevents an insertion, committing the limit event and footer with Limited set to true.
    /// The budget counts JSON payload bytes and excludes SQLite overhead. The publisher remains caller-owned.</remarks>
    public static KotlinSqliteRecordingHandle? StartKotlinSqliteRecording(Func<StreamSessionStatisticsSnapshot?> snapshot,
        string directory, KotlinRecordingMetadata metadata, TimeSpan? interval = null,
        long maximumPayloadBytes = 8 * 1024 * 1024, CancellationToken cancellation = default) =>
        StartPublishingRecording(snapshot, directory, metadata, interval, maximumPayloadBytes,
            cancellation, finishAtLimit: true);

    private static KotlinSqliteRecordingHandle? StartPublishingRecording(Func<StreamSessionStatisticsSnapshot?> snapshot,
        string directory, KotlinRecordingMetadata metadata, TimeSpan? interval,
        long maximumPayloadBytes, CancellationToken cancellation, bool finishAtLimit)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var period = ValidateKotlinRecorder(directory, metadata, interval, maximumPayloadBytes, cancellation);
        var initial = snapshot();
        if (initial is null)
            return null;

        var id = Guid.NewGuid();
        return new(id, RunAsync());

        async Task<KotlinSqliteRecordingResult> RunAsync()
        {
            var start = (Stopwatch.GetTimestamp(), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            using var timer = new PeriodicTimer(period);
            return await RecordKotlinSqliteCoreAsync(id, directory, metadata, maximumPayloadBytes,
                (sink, started) => RecordPublishingSnapshotsAsync(sink, started, snapshot, initial, timer, cancellation, finishAtLimit),
                cancellation, start).ConfigureAwait(false);
        }
    }

    private static TimeSpan ValidateKotlinRecorder(string directory, KotlinRecordingMetadata metadata,
        TimeSpan? interval, long maximumPayloadBytes, CancellationToken cancellation)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ValidateKotlinMetadata(metadata);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumPayloadBytes, 4096);
        TimeSpan period = interval ?? TimeSpan.FromSeconds(1);
        if (period < TimeSpan.FromMilliseconds(100) || period.TotalMilliseconds > uint.MaxValue - 1)
            throw new ArgumentOutOfRangeException(nameof(interval));
        cancellation.ThrowIfCancellationRequested();
        return period;
    }

    private static async Task<KotlinSqliteRecordingResult> RecordKotlinSqliteCoreAsync(Guid id, string directory,
        KotlinRecordingMetadata metadata,
        long maximumPayloadBytes, Func<KotlinRecorderSink, long, Task> record, CancellationToken cancellation,
        (long Timestamp, long WallTime)? start = null)
    {
        string folder = Path.GetFullPath(directory);
        Directory.CreateDirectory(folder);
        string destination = Path.Combine(folder, $"{id:D}.sqlite");
        var (started, wallTime) = start ?? (Stopwatch.GetTimestamp(), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var projection = new KotlinRecordingWriter(id, metadata, wallTime, maximumPayloadBytes);
        await WriteSqliteAsync(destination, database =>
        {
            projection.Initialize(database);
            return Task.CompletedTask;
        }, cancellation, useWal: true).ConfigureAwait(false);

        using var sqlite = SqliteDatabase.Open(destination);
        sqlite.Execute("PRAGMA busy_timeout = 5000;");
        using var sink = new KotlinRecorderSink(sqlite, projection, started);
        await record(sink, started).ConfigureAwait(false);

        sqlite.Execute("BEGIN;");
        projection.Complete(sqlite, ToNanoseconds(Stopwatch.GetElapsedTime(started)), projection.Limited);
        sqlite.Execute("COMMIT;");
        return new(id, projection.Limited);
    }

    private static async Task RecordPublishingSnapshotsAsync(KotlinRecorderSink sink, long started,
        Func<StreamSessionStatisticsSnapshot?> snapshot, StreamSessionStatisticsSnapshot initial,
        PeriodicTimer timer, CancellationToken cancellation, bool finishAtLimit)
    {
        long attempt = initial.Attempt ?? 1;
        long elapsedTicks;
        try
        {
            await sink.WritePublishingSnapshotAsync(initial, 0, attempt).ConfigureAwait(false);
            // A tick may already be pending after setup. Yield before the loop so slow samples cannot hold the caller.
            await sink.FlushAsync().ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            while (true)
            {
                if ((finishAtLimit && sink.Limited) || !await timer.WaitForNextTickAsync(cancellation).ConfigureAwait(false))
                    return;
                var current = snapshot();
                elapsedTicks = Stopwatch.GetElapsedTime(started).Ticks;
                if (current is null)
                    break;

                attempt = current.Attempt ?? attempt;
                await sink.WritePublishingSnapshotAsync(current, elapsedTicks, attempt).ConfigureAwait(false);
                await sink.FlushAsync().ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            return;
        }

        await sink.WriteLineAsync(JsonSerializer.Serialize(new
        {
            Type = "lifecycle",
            Kind = nameof(StreamSessionEventKind.SessionClosed),
            ElapsedTicks = elapsedTicks,
            Attempt = attempt
        })).ConfigureAwait(false);
        await sink.FlushAsync().ConfigureAwait(false);
    }

    private sealed class KotlinRecorderSink(SqliteDatabase sqlite, KotlinRecordingWriter projection, long started) : TextWriter
    {
        private bool transactionOpen;

        public override Encoding Encoding => Encoding.UTF8;
        internal bool Limited => projection.Limited;

        internal Task WritePublishingSnapshotAsync(StreamSessionStatisticsSnapshot snapshot, long elapsedTicks, long attempt)
        {
            if (projection.Limited)
            {
                projection.TrackLimitedLifecycle(attempt, nameof(StreamSessionEventKind.PublishStarted), hasError: false);
                return Task.CompletedTask;
            }

            return WriteProjectedLineAsync(JsonSerializer.Serialize(new
            {
                Type = "statistics",
                ElapsedTicks = elapsedTicks,
                Attempt = attempt,
                Mode = nameof(StreamSessionMode.Publish),
                Statistics = snapshot.Connection,
                snapshot.Media
            }), snapshot.Media?.Encoding?.EncoderVideoTargetBitrate);
        }

        public override Task WriteLineAsync(string? value) => WriteProjectedLineAsync(value, null);

        private Task WriteProjectedLineAsync(string? value, int? observedVideoTarget)
        {
            if (value is null)
                return Task.CompletedTask;

            using var row = JsonDocument.Parse(value);
            JsonElement entry = row.RootElement;
            if (projection.Limited)
            {
                projection.TrackLimitedLifecycle(entry);
                return Task.CompletedTask;
            }

            if (!transactionOpen)
            {
                sqlite.Execute("BEGIN;");
                transactionOpen = true;
            }

            projection.Append(sqlite, entry, ToNanoseconds(TimeSpan.FromTicks(entry.GetProperty("ElapsedTicks").GetInt64())),
                observedVideoTarget);
            return Task.CompletedTask;
        }

        public override Task FlushAsync()
        {
            if (!transactionOpen)
                return Task.CompletedTask;

            projection.UpdateLiveSummary(sqlite, ToNanoseconds(Stopwatch.GetElapsedTime(started)));
            sqlite.Execute("COMMIT;");
            transactionOpen = false;
            return Task.CompletedTask;
        }
    }
}
