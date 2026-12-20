using System.Text;

namespace HaishinKit.Streaming;

public sealed partial class StreamSessionArchive
{
    /// <summary>Exports a completed recording to a standalone SQLite database at a new file path.</summary>
    /// <remarks>Schema version 1 stores all archived rows, including the footer when present.
    /// The records table contains sequence, elapsed_ticks, recorded_at_ms, attempt, record_type
    /// and payload_json columns. Sort by sequence for archive order or by elapsed_ticks and
    /// sequence for timeline order. The payload is the original C# JSON row.</remarks>
    public Task ExportSqliteAsync(Guid id, string destinationPath, CancellationToken cancellation = default) =>
        WriteSqliteAsync(destinationPath, async database =>
        {
            database.Execute("PRAGMA user_version = 1;" +
                "CREATE TABLE recording (recording_id TEXT PRIMARY KEY);" +
                "CREATE TABLE records (sequence INTEGER PRIMARY KEY, elapsed_ticks INTEGER NOT NULL, " +
                "recorded_at_ms INTEGER NOT NULL, attempt INTEGER, record_type TEXT NOT NULL, payload_json TEXT NOT NULL);" +
                "CREATE INDEX records_timeline ON records(elapsed_ticks, sequence);");
            database.Execute($"INSERT INTO recording VALUES ('{id:N}');");

            await foreach (var row in ReadRowsAsync(id, cancellation).ConfigureAwait(false))
            {
                string attempt = ReadAttempt(row.Entry)?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "NULL";
                string type = SqliteText(row.Entry.GetProperty("Type").GetString()!);
                string payload = SqliteText(row.Entry.GetRawText());
                database.Execute(FormattableString.Invariant(
                    $"INSERT INTO records VALUES (NULL,{row.Elapsed.Ticks},{row.At.ToUnixTimeMilliseconds()},{attempt},{type},{payload});"));
            }
        }, cancellation);

    private static async Task WriteSqliteAsync(string destinationPath, Func<SqliteDatabase, Task> write,
        CancellationToken cancellation, bool useWal = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);
        cancellation.ThrowIfCancellationRequested();
        string destination = Path.GetFullPath(destinationPath);
        string parent = Path.GetDirectoryName(destination) ??
            throw new ArgumentException("Select a file path for the SQLite export.", nameof(destinationPath));
        string temporary = Path.Combine(parent, $".haishinkit-{Guid.NewGuid():N}.tmp");
        using (new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
        }

        try
        {
            using (var database = SqliteDatabase.Open(temporary))
            {
                if (useWal)
                    database.EnableWriteAheadLogging();
                database.Execute("BEGIN;");
                await write(database).ConfigureAwait(false);
                cancellation.ThrowIfCancellationRequested();
                database.Execute("COMMIT;");
                if (useWal)
                    database.CheckpointStagingWal();
            }
            cancellation.ThrowIfCancellationRequested();
            if (useWal && new FileInfo(temporary + "-wal") is { Exists: true, Length: > 0 })
                throw new IOException("The staging SQLite WAL still contains data.");
            File.Move(temporary, destination);
        }
        finally
        {
            File.Delete(temporary);
            if (useWal)
            {
                File.Delete(temporary + "-wal");
                File.Delete(temporary + "-shm");
            }
        }
    }

    // Encode arbitrary text as UTF-8 to preserve SQL quotes and embedded NUL characters.
    private static string SqliteText(string value) =>
        $"CAST(X'{Convert.ToHexString(Encoding.UTF8.GetBytes(value))}' AS TEXT)";
}
