namespace HaishinKit.Streaming;

/// <summary>Opt-in limits for a dedicated diagnostic directory.</summary>
/// <remarks>The defaults match the Kotlin recording policy. Completing a recording can remove
/// older completed archives in the directory. Existing one-argument archive construction is unlimited.</remarks>
public sealed record StreamSessionArchiveRetention(int MaxRecordings = 20,
    long MaxRecordingBytes = 8L * 1024 * 1024, long MaxTotalBytes = 40L * 1024 * 1024)
{
    internal const int FooterReserve = 512;

    /// <summary>Bytes reserved for lifecycle events when statistics samples reach their limit.</summary>
    /// <remarks>A positive reserve reduces the budget available to statistics samples.
    /// When PreserveLifecycleEventsAfterLimit is disabled, zero retains the complete-line prefix
    /// policy and a positive reserve preserves events while the recording has room.</remarks>
    public long LifecycleEventReserveBytes { get; init; }

    /// <summary>Retains lifecycle events even after the recording byte limit stops statistics samples.</summary>
    /// <remarks>The recording may exceed MaxRecordingBytes and the newest recording may exceed
    /// MaxTotalBytes on its own. Directory pruning still applies to older completed recordings.
    /// Leave this disabled when a hard per-recording byte limit is required.</remarks>
    public bool PreserveLifecycleEventsAfterLimit { get; init; }

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(MaxRecordings);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxRecordingBytes, FooterReserve);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxTotalBytes, MaxRecordingBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(LifecycleEventReserveBytes);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(LifecycleEventReserveBytes, MaxRecordingBytes - FooterReserve);
    }
}

public sealed partial class StreamSessionArchive
{
    private readonly StreamSessionArchiveRetention? retention;

    /// <summary>Opens an archive with automatic pruning of older completed recordings.</summary>
    /// <remarks>Use a directory dedicated to diagnostic recordings. Pruning runs after
    /// publishing a recording; pruning failures surface to the caller and leave the recording available.</remarks>
    public StreamSessionArchive(string directory, StreamSessionArchiveRetention retention) : this(directory)
    {
        ArgumentNullException.ThrowIfNull(retention);
        retention.Validate();
        this.retention = retention;
    }

    private async Task CompleteRecordingAsync(Guid id, string temporary, string destination)
    {
        if (retention is null)
        {
            File.Move(temporary, destination);
            return;
        }

        // An on-disk lock also coordinates cooperating archive instances that use
        // different aliases for the same directory. Retain the lock file between uses.
        using var lease = await AcquireRetentionLeaseAsync().ConfigureAwait(false);
        File.Move(temporary, destination);
        long bytes = new FileInfo(destination).Length;
        int count = 1;
        bool keepOlder = true;
        foreach (var recording in List())
        {
            if (recording.Id == id)
                continue;
            if (keepOlder && count < retention.MaxRecordings &&
                recording.Length <= retention.MaxTotalBytes - bytes)
            {
                bytes += recording.Length;
                count++;
            }
            else
            {
                keepOlder = false;
                Delete(recording.Id);
            }
        }
    }

    private async Task<FileStream> AcquireRetentionLeaseAsync()
    {
        string path = Path.Combine(directory, ".haishinkit-retention.lock");
        while (true)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33)
            {
                // Finalization must wait for other writers even after recording has stopped.
                await Task.Delay(50).ConfigureAwait(false);
            }
        }
    }


    private sealed class LimitedRecordingWriter(Stream stream, StreamSessionArchiveRetention policy) : StreamWriter(stream)
    {
        private long written;
        private long ContentBudget => policy.MaxRecordingBytes - StreamSessionArchiveRetention.FooterReserve;
        private bool PreservesLifecycleEvents => policy.PreserveLifecycleEventsAfterLimit || policy.LifecycleEventReserveBytes > 0;
        public bool Limited { get; private set; }
        public bool LifecycleEventsLimited { get; private set; }

        public override Task WriteLineAsync(string? value)
        {
            if (Limited)
                return Task.CompletedTask;
            long size = GetLineSize(value);
            if (size <= ContentBudget - policy.LifecycleEventReserveBytes - written)
                return WriteCountedAsync(value, size);

            Limited = true;
            if (!PreservesLifecycleEvents || value is null)
                return Task.CompletedTask;

            using var row = System.Text.Json.JsonDocument.Parse(value);
            var entry = row.RootElement;
            var marker = new
            {
                Type = "lifecycle", At = entry.GetProperty("At").GetDateTimeOffset(),
                ElapsedTicks = entry.GetProperty("ElapsedTicks").GetInt64(),
                Attempt = ReadAttempt(entry), Kind = "RecordingLimit"
            };
            return WriteLifecycleAsync(System.Text.Json.JsonSerializer.Serialize(marker));
        }

        public Task WriteLifecycleAsync(string value)
        {
            if (!PreservesLifecycleEvents)
                return WriteLineAsync(value);

            long size = GetLineSize(value);
            if (policy.PreserveLifecycleEventsAfterLimit || size <= ContentBudget - written)
                return WriteCountedAsync(value, size);

            LifecycleEventsLimited = true;
            return Task.CompletedTask;
        }

        public Task WriteFooterAsync(string value) => base.WriteLineAsync(value);

        private long GetLineSize(string? value) =>
            Encoding.GetByteCount(NewLine) + (long)Encoding.GetByteCount(value ?? string.Empty);

        private Task WriteCountedAsync(string? value, long size)
        {
            written += size;
            return base.WriteLineAsync(value);
        }
    }
}
