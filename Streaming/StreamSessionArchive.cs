using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace HaishinKit.Streaming;

/// <summary>Describes one completed local diagnostic recording.</summary>
public sealed record StreamSessionRecording(Guid Id, DateTimeOffset LastModified, long Length);

/// <summary>Reports the current state of a diagnostic recording.</summary>
/// <param name="Id">The identifier of the recording.</param>
/// <param name="IsRecording">Whether the recording is active.</param>
/// <param name="IsLimited">Whether the configured retention policy dropped any records.</param>
/// <param name="LatestSample">The latest observed sample, including samples dropped by the archive limit.</param>
/// <param name="Error">The failure that ended the recording, if any.</param>
public sealed record StreamSessionRecordingState(Guid Id, bool IsRecording, bool IsLimited,
    StreamSessionRecordedSample? LatestSample, Exception? Error);

/// <summary>A transport statistics sample at a time relative to the recording start.</summary>
public sealed record StreamSessionRecordedSample(DateTimeOffset At, TimeSpan Elapsed, ConnectionStatistics Statistics)
{
    /// <summary>Capture and encoder metrics when recorded with the connection sample.</summary>
    public StreamSessionMediaStatistics? Media { get; init; }

    /// <summary>The recorded connection attempt, if available.</summary>
    public long? Attempt { get; init; }
}

/// <summary>Stores, lists, reads, exports, and deletes newline-delimited session diagnostics.</summary>
public sealed partial class StreamSessionArchive
{
    private readonly string directory;

    public StreamSessionArchive(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        this.directory = Path.GetFullPath(directory);
    }

    /// <summary>Records until cancellation and then makes the completed recording available to readers.</summary>
    /// <remarks>Use a separate cancellation token for each recording. Starting a recording does not connect the session.</remarks>
    public Task<Guid> RecordAsync(StreamSession session, TimeSpan? interval = null, bool resetInterval = true,
        CancellationToken cancellation = default) =>
        RecordAsync(session, interval, resetInterval, progress: null, cancellation);

    /// <summary>Records and reports live state and the latest sample until cancellation or failure.</summary>
    /// <remarks>Callbacks follow the recording loop and continue for live samples after the archive reaches its limit.
    /// Supply an <see cref="IProgress{T}"/> implementation that does not throw. A stopped recording becomes readable
    /// before its completion notification. A failure is reported and also faults the returned task.</remarks>
    public Task<Guid> RecordWithProgressAsync(StreamSession session, IProgress<StreamSessionRecordingState> progress,
        TimeSpan? interval = null, bool resetInterval = true, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(progress);
        return RecordAsync(session, interval, resetInterval, progress, cancellation);
    }

    private async Task<Guid> RecordAsync(StreamSession session, TimeSpan? interval, bool resetInterval,
        IProgress<StreamSessionRecordingState>? progress, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(session);
        cancellation.ThrowIfCancellationRequested();
        var id = Guid.NewGuid();
        string destination = GetPath(id);
        string temporary = destination + ".partial";
        bool ownsTemporary = false;
        bool isLimited = false;
        LimitedRecordingWriter? limited = null;
        StreamSessionRecordedSample? latest = null;
        void OnTick(StreamSessionRecordedSample? sample)
        {
            bool previousLimit = isLimited;
            isLimited = limited is { Limited: true } or { LifecycleEventsLimited: true };
            latest = sample ?? latest;
            if (sample is not null || previousLimit != isLimited)
                progress!.Report(new(id, true, isLimited, latest, null));
        }

        try
        {
            Directory.CreateDirectory(directory);
            var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 4096, useAsync: true);
            ownsTemporary = true;
            await using (var writer = retention is null ? new StreamWriter(stream) :
                new LimitedRecordingWriter(stream, retention))
            {
                long started = Stopwatch.GetTimestamp();
                DateTimeOffset startedAt = DateTimeOffset.UtcNow;
                limited = writer as LimitedRecordingWriter;
                await StreamSessionRecorder.RecordAsync(session, writer, interval, resetInterval, cancellation,
                    started, limited is null ? null : limited.WriteLifecycleAsync,
                    progress is null ? null : OnTick,
                    progress is null ? null : () => progress.Report(new(id, true, false, null, null)))
                    .ConfigureAwait(false);
                isLimited = limited is { Limited: true } or { LifecycleEventsLimited: true };
                var metadata = new { Type = "recording_end", At = DateTimeOffset.UtcNow,
                    ElapsedTicks = Stopwatch.GetElapsedTime(started).Ticks, StartedAt = startedAt,
                    Limited = isLimited,
                    LifecycleEventsLimited = limited?.LifecycleEventsLimited ?? false };
                string footer = JsonSerializer.Serialize(metadata);
                if (limited is not null)
                    await limited.WriteFooterAsync(footer).ConfigureAwait(false);
                else
                    await writer.WriteLineAsync(footer).ConfigureAwait(false);
            }
            await CompleteRecordingAsync(id, temporary, destination).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            if (ownsTemporary)
                File.Delete(temporary);
            isLimited = limited is { Limited: true } or { LifecycleEventsLimited: true };
            progress?.Report(new(id, false, isLimited, latest, error));
            throw;
        }
        progress?.Report(new(id, false, isLimited, latest, null));
        return id;
    }

    public IReadOnlyList<StreamSessionRecording> List()
    {
        if (!Directory.Exists(directory))
            return [];

        var recordings = new List<StreamSessionRecording>();
        foreach (string path in Directory.EnumerateFiles(directory, "*.jsonl"))
        {
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out Guid id))
                continue;
            var file = new FileInfo(path);
            try { recordings.Add(new(id, file.LastWriteTimeUtc, file.Length)); }
            catch (FileNotFoundException) { }
        }
        return recordings.OrderByDescending(recording => recording.LastModified).ThenBy(recording => recording.Id).ToArray();
    }

    /// <summary>Reads the event and statistics records in archive order.</summary>
    public async IAsyncEnumerable<JsonElement> ReadAsync(Guid id,
        [EnumeratorCancellation] CancellationToken cancellation = default)
    {
        await foreach (var entry in ReadEntriesAsync(id, cancellation).ConfigureAwait(false))
        {
            if (entry.ValueKind != JsonValueKind.Object || !entry.TryGetProperty("Type", out var type) ||
                type.ValueKind != JsonValueKind.String ||
                type.GetString() != "recording_end")
                yield return entry;
        }
    }

    private async IAsyncEnumerable<JsonElement> ReadEntriesAsync(Guid id,
        [EnumeratorCancellation] CancellationToken cancellation)
    {
        using var reader = new StreamReader(OpenRead(id));
        while (await reader.ReadLineAsync(cancellation).ConfigureAwait(false) is { } line)
            yield return JsonSerializer.Deserialize<JsonElement>(line);
    }

    /// <summary>Returns the latest sample at or before the requested elapsed time, or null.</summary>
    /// <remarks>Older archives use their first recorded timestamp as the origin and clamp backward clock changes.</remarks>
    public Task<StreamSessionRecordedSample?> SampleAtAsync(Guid id, TimeSpan elapsed,
        CancellationToken cancellation = default) =>
        FindSampleAsync(id, elapsed, cancellation);

    /// <summary>Returns the most recent statistics sample, or null when no samples were recorded.</summary>
    public Task<StreamSessionRecordedSample?> LatestSampleAsync(Guid id, CancellationToken cancellation = default) =>
        FindSampleAsync(id, limit: null, cancellation);

    /// <summary>Returns the latest sample at or before the recording-relative time for one attempt.</summary>
    public Task<StreamSessionRecordedSample?> SampleForAttemptAtAsync(Guid id, long attempt, TimeSpan elapsed,
        CancellationToken cancellation = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(attempt);
        return FindSampleAsync(id, elapsed, cancellation, attempt);
    }

    /// <summary>Returns the most recent sample recorded for one attempt.</summary>
    public Task<StreamSessionRecordedSample?> LatestSampleForAttemptAsync(Guid id, long attempt,
        CancellationToken cancellation = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(attempt);
        return FindSampleAsync(id, limit: null, cancellation, attempt);
    }

    private async Task<StreamSessionRecordedSample?> FindSampleAsync(Guid id, TimeSpan? limit,
        CancellationToken cancellation, long? attempt = null)
    {
        if (limit < TimeSpan.Zero)
            return null;

        (DateTimeOffset At, TimeSpan Elapsed, JsonElement Entry)? selected = null;
        await foreach (var row in ReadRowsAsync(id, cancellation).ConfigureAwait(false))
        {
            if (row.Entry.GetProperty("Type").GetString() != "statistics" ||
                (attempt is not null && ReadAttempt(row.Entry) != attempt))
                continue;

            if (limit is null || (row.Elapsed <= limit.Value && (selected is null || row.Elapsed >= selected.Value.Elapsed)))
                selected = row;
        }
        if (selected is not { } sample)
            return null;

        var statistics = sample.Entry.GetProperty("Statistics").Deserialize<ConnectionStatistics>()
            ?? throw new JsonException("The recording has an empty statistics sample.");
        var media = sample.Entry.TryGetProperty("Media", out var storedMedia)
            ? storedMedia.Deserialize<StreamSessionMediaStatistics>() : null;
        return new(sample.At, sample.Elapsed, statistics) { Media = media, Attempt = ReadAttempt(sample.Entry) };
    }

    private async IAsyncEnumerable<(DateTimeOffset At, TimeSpan Elapsed, JsonElement Entry)> ReadRowsAsync(Guid id,
        [EnumeratorCancellation] CancellationToken cancellation)
    {
        DateTimeOffset? first = null;
        TimeSpan legacyElapsed = TimeSpan.Zero;
        await foreach (var entry in ReadEntriesAsync(id, cancellation).ConfigureAwait(false))
        {
            DateTimeOffset at = entry.GetProperty("At").GetDateTimeOffset();
            first ??= at;
            TimeSpan elapsed;
            if (entry.TryGetProperty("ElapsedTicks", out var ticks))
            {
                elapsed = TimeSpan.FromTicks(ticks.GetInt64());
            }
            else
            {
                TimeSpan wallClockElapsed = at - first.Value;
                if (entry.GetProperty("Type").GetString() == "statistics")
                {
                    if (wallClockElapsed > legacyElapsed)
                        legacyElapsed = wallClockElapsed;
                    elapsed = legacyElapsed;
                }
                else
                {
                    elapsed = wallClockElapsed > TimeSpan.Zero ? wallClockElapsed : TimeSpan.Zero;
                }
            }
            yield return (at, elapsed, entry);
        }
    }

    public async Task ExportAsync(Guid id, Stream destination, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        await using var source = OpenRead(id);
        await source.CopyToAsync(destination, cancellation).ConfigureAwait(false);
    }

    public void Delete(Guid id) => File.Delete(GetPath(id));

    private FileStream OpenRead(Guid id) =>
        new(GetPath(id), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
            bufferSize: 4096, useAsync: true);

    private string GetPath(Guid id) => Path.Combine(directory, id.ToString("N") + ".jsonl");
}
