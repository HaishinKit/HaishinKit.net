using System.Globalization;
using System.Text;
using System.Text.Json;

namespace HaishinKit.Streaming;

/// <summary>Summary of a Kotlin v1 SQLite recording, based on committed rows.</summary>
public sealed record KotlinSqliteRecordingSummary(Guid Id, long StartedAtMillis, long DurationMillis,
    string Protocol, string VideoCodec, string AudioCodec, string Status, long SampleCount,
    double? AverageSendBitrate, double? PeakSendBitrate, bool Limited, bool HasEndRecord);

/// <summary>A recorded sample and the original Kotlin statistics object.</summary>
public sealed record KotlinSqliteRecordedSample(Guid AttemptId, long TimestampMillis, long ElapsedNanos,
    int? TargetVideoBitrate, JsonElement Statistics);

/// <summary>A recorded stream event.</summary>
public sealed record KotlinSqliteRecordedEvent(Guid AttemptId, long TimestampMillis, long ElapsedNanos,
    string Name, string? Reason);

/// <summary>A measured send bitrate in bits per second.</summary>
public sealed record KotlinSqliteRatePoint(Guid AttemptId, long ElapsedNanos, double SendBitrate);

/// <summary>Reads a Kotlin v1 SQLite stream diagnostics recording.</summary>
/// <remarks>Each query opens a read-only connection and sees the latest committed data. During a recording,
/// leave its SQLite sidecar files alongside it. Use a finalized and checkpointed file for transfer.</remarks>
public sealed class KotlinSqliteRecording
{
    private readonly string path;
    private readonly string databaseId;

    private KotlinSqliteRecording(string path, string databaseId)
    {
        this.path = path;
        this.databaseId = databaseId;
        Id = Guid.ParseExact(databaseId, "D");
    }

    /// <summary>Gets the ID stored in the database.</summary>
    public Guid Id { get; }

    /// <summary>Opens an existing recording file. Its name may differ from the stored recording ID.</summary>
    public static KotlinSqliteRecording Open(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string fullPath = Path.GetFullPath(path);
        using var database = OpenDatabase(fullPath);
        return new(fullPath, ReadRecordingId(database));
    }

    /// <summary>Lists valid UUID-named recordings in a directory by descending start time.</summary>
    /// <remarks>Files that cannot be opened or are not matching Kotlin recordings are skipped.</remarks>
    public static IReadOnlyList<KotlinSqliteRecordingSummary> List(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        if (!Directory.Exists(directory))
            return Array.Empty<KotlinSqliteRecordingSummary>();

        var summaries = new List<KotlinSqliteRecordingSummary>();
        foreach (string path in Directory.EnumerateFiles(directory, "*.sqlite"))
        {
            if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "D", out Guid id))
                continue;
            try
            {
                var recording = Open(path);
                if (recording.Id == id)
                    summaries.Add(recording.GetSummary());
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                // A file may be incompatible, or move or disappear during enumeration.
            }
        }
        return summaries.OrderByDescending(summary => summary.StartedAtMillis).ThenBy(summary => summary.Id).ToArray();
    }

    /// <summary>Reads the current recording summary. HasEndRecord indicates whether the most recently stored attempt has an end record.</summary>
    public KotlinSqliteRecordingSummary GetSummary()
    {
        using var database = OpenDatabase(path);
        var summaries = database.Query(
            "SELECT r.started_at_ms, r.duration_ms, r.protocol, r.video_codec, r.audio_codec, r.status, " +
            "r.sample_count, r.bitrate_sum, r.peak_bitrate, r.limited, EXISTS(SELECT 1 FROM records e " +
            "WHERE e.recording_id=r.recording_id AND e.record_type='end' AND e.attempt_id=(" +
            "SELECT latest.attempt_id FROM records latest WHERE latest.recording_id=r.recording_id " +
            "ORDER BY latest.sequence DESC LIMIT 1)) " +
            $"FROM recordings r WHERE r.recording_id='{databaseId}';",
            row =>
            {
                long count = row.GetInt64(6);
                return new KotlinSqliteRecordingSummary(Id, row.GetInt64(0), row.GetInt64(1), row.RequireText(2),
                    row.RequireText(3), row.RequireText(4), row.RequireText(5), count,
                    count > 0 ? row.GetDouble(7) / count : null, count > 0 ? row.GetDouble(8) : null,
                    row.GetInt64(9) != 0, row.GetInt64(10) != 0);
            });
        if (summaries.Count != 1)
            throw new InvalidDataException("The recording summary is missing or has changed identity.");
        return summaries[0];
    }

    /// <summary>Reads the most recent committed sample, or null before the first sample.</summary>
    public KotlinSqliteRecordedSample? GetLatestSample() => GetSampleAt(long.MaxValue);

    /// <summary>Reads the last sample at or before the requested elapsed nanoseconds.</summary>
    public KotlinSqliteRecordedSample? GetSampleAt(long elapsedNanos)
    {
        using var database = OpenDatabase(path);
        var samples = database.Query(
            "SELECT attempt_id, timestamp_ms, elapsed_ns, payload_json FROM records " +
            $"WHERE recording_id='{databaseId}' AND record_type='sample' " +
            $"AND elapsed_ns<={elapsedNanos.ToString(CultureInfo.InvariantCulture)} " +
            "ORDER BY elapsed_ns DESC, sequence DESC LIMIT 1;", row =>
            {
                using var json = JsonDocument.Parse(row.RequireText(3));
                var payload = json.RootElement;
                int? targetVideoBitrate = payload.TryGetProperty("targetVideoBitrate", out var target) &&
                    target.ValueKind == JsonValueKind.Number && target.TryGetInt32(out int bitrate) ? bitrate : null;
                return new KotlinSqliteRecordedSample(ReadGuid(row.RequireText(0)), row.GetInt64(1), row.GetInt64(2),
                    targetVideoBitrate, payload.GetProperty("statistics").Clone());
            });
        return samples.Count == 0 ? null : samples[0];
    }

    /// <summary>Reads the latest events in timeline order, up to the requested limit.</summary>
    public IReadOnlyList<KotlinSqliteRecordedEvent> GetEvents(int limit = 100)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, 10000);
        using var database = OpenDatabase(path);
        var events = database.Query(
            "SELECT attempt_id, timestamp_ms, elapsed_ns, payload_json FROM records " +
            $"WHERE recording_id='{databaseId}' AND record_type='event' " +
            $"ORDER BY elapsed_ns DESC, sequence DESC LIMIT {limit.ToString(CultureInfo.InvariantCulture)};", row =>
            {
                using var json = JsonDocument.Parse(row.RequireText(3));
                var payload = json.RootElement;
                string? reason = payload.TryGetProperty("reason", out var value) ? value.GetString() : null;
                return new KotlinSqliteRecordedEvent(ReadGuid(row.RequireText(0)), row.GetInt64(1), row.GetInt64(2),
                    payload.GetProperty("event").GetString() ?? throw new InvalidDataException("Missing event name."),
                    reason);
            });
        events.Reverse();
        return events;
    }

    /// <summary>Reads the send bitrate samples in timeline order, including samples from all attempts.</summary>
    public IReadOnlyList<KotlinSqliteRatePoint> GetSendRatePoints()
    {
        using var database = OpenDatabase(path);
        return database.Query("SELECT attempt_id, elapsed_ns, send_bitrate FROM records " +
            $"WHERE recording_id='{databaseId}' AND record_type='sample' ORDER BY elapsed_ns, sequence;",
            row => new KotlinSqliteRatePoint(ReadGuid(row.RequireText(0)), row.GetInt64(1), row.GetDouble(2)));
    }

    /// <summary>Writes the committed Kotlin record envelopes as UTF-8 JSON Lines, in timeline order.</summary>
    /// <remarks>Includes unknown fields and all record types. Reads a single SQLite snapshot and leaves
    /// the destination open. A failed or canceled export may leave partial output.</remarks>
    public async Task ExportJsonLinesAsync(Stream destination, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (!destination.CanWrite)
            throw new ArgumentException("A writable destination stream is required.", nameof(destination));
        cancellation.ThrowIfCancellationRequested();

        using var database = OpenDatabase(path);
        bool found = false;
        foreach (string payload in database.EnumerateRows(
            "SELECT payload_json FROM records " +
            $"WHERE recording_id='{databaseId}' ORDER BY elapsed_ns, sequence;",
            row => row.RequireText(0), cancellation))
        {
            found = true;
            byte[] line = new byte[checked(Encoding.UTF8.GetByteCount(payload) + 1)];
            Encoding.UTF8.GetBytes(payload, line);
            line[^1] = (byte)'\n';
            await destination.WriteAsync(line, cancellation).ConfigureAwait(false);
        }
        if (!found)
            throw new InvalidDataException("No records were found for this Kotlin recording.");
    }

    /// <summary>Exports a standalone Kotlin v1 database to a new file without changing the source.</summary>
    /// <remarks>Reads a committed snapshot, including data in a live recording's WAL. The destination
    /// is published only after the copy completes. An existing file is preserved.</remarks>
    public Task ExportSqliteAsync(string destinationPath, CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        string destination = Path.GetFullPath(destinationPath);
        return Task.Run(() => ExportSqlite(destination, cancellation), cancellation);
    }

    private void ExportSqlite(string destination, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (File.Exists(destination) || Directory.Exists(destination))
            throw new IOException("The SQLite export destination already exists.");
        string directory = Path.GetDirectoryName(destination) ??
            throw new ArgumentException("Select a file path for the SQLite export.", nameof(destination));
        string staging = Path.Combine(directory, $".haishinkit-{Guid.NewGuid():N}.tmp");
        using (new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }

        try
        {
            using (var source = OpenDatabase(path, snapshot: true))
            using (var copy = SqliteDatabase.Open(staging))
            {
                if (ReadRecordingId(source) != databaseId)
                    throw new InvalidDataException("The SQLite recording has changed identity.");

                source.BackupTo(copy, cancellation);
                var modes = copy.Query("PRAGMA journal_mode = DELETE;", row => row.GetText(0));
                if (modes.Count != 1 || modes[0] != "delete")
                    throw new IOException("The SQLite export could not be made standalone.");
            }

            cancellation.ThrowIfCancellationRequested();
            if (File.Exists(staging + "-wal") || File.Exists(staging + "-shm") || File.Exists(staging + "-journal"))
                throw new IOException("The staged SQLite export still has sidecar files.");
            ValidateSqliteExportDestination(destination);
            File.Move(staging, destination);
        }
        finally
        {
            File.Delete(staging);
            File.Delete(staging + "-wal");
            File.Delete(staging + "-shm");
            File.Delete(staging + "-journal");
        }
    }

    private static void ValidateSqliteExportDestination(string destination)
    {
        string name = Path.GetFileName(destination).TrimEnd(' ', '.');
        if (name.EndsWith("-wal", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith("-shm", StringComparison.OrdinalIgnoreCase) ||
            name.EndsWith("-journal", StringComparison.OrdinalIgnoreCase))
            throw new IOException("The SQLite export destination uses a reserved sidecar suffix.");
        if (Path.Exists(destination) || Path.Exists(destination + "-wal") ||
            Path.Exists(destination + "-shm") || Path.Exists(destination + "-journal"))
            throw new IOException("The SQLite export destination or its sidecar already exists.");
    }

    private static string ReadRecordingId(SqliteDatabase database)
    {
        var ids = database.Query("SELECT recording_id FROM recordings LIMIT 2;", row => row.GetText(0));
        if (ids.Count != 1 || !Guid.TryParseExact(ids[0], "D", out Guid id) ||
            !id.ToString("D").Equals(ids[0], StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Expected one Kotlin recording with a UUID recording ID.");
        return ids[0]!;
    }

    private static Guid ReadGuid(string value) => Guid.TryParseExact(value, "D", out Guid id)
        ? id : throw new InvalidDataException("Expected a UUID attempt ID.");

    private static SqliteDatabase OpenDatabase(string path, bool snapshot = false)
    {
        var database = SqliteDatabase.Open(path, readOnly: true);
        try
        {
            database.Execute("PRAGMA busy_timeout = 5000;");
            if (snapshot)
                database.Execute("BEGIN;");
            var versions = database.Query("PRAGMA user_version;", row => row.GetInt64(0));
            if (versions.Count != 1 || versions[0] != 1)
                throw new InvalidDataException("Unsupported Kotlin recording database version.");
            return database;
        }
        catch
        {
            database.Dispose();
            throw;
        }
    }
}
