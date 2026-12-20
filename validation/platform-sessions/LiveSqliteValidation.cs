using HaishinKit.Streaming;

static class LiveSqliteValidation
{
    public static async Task RunAsync(string root, CancellationToken token)
    {
        var folder = Path.Combine(root, "live");
        var metadata = new KotlinRecordingMetadata("RTMP", "H264", "Opus", 900_000);
        var interval = TimeSpan.FromMilliseconds(100);
        var sample = new StreamSessionStatisticsSnapshot(
            new ConnectionStatistics(default, default, TimeSpan.FromSeconds(1)), null);
        string PathFor(Guid id) => Path.Combine(folder, $"{id:D}.sqlite");
        KotlinSqliteRecording Open(Guid id) => KotlinSqliteRecording.Open(PathFor(id));
        KotlinSqliteRecordingHandle Start(Func<StreamSessionStatisticsSnapshot?> read, CancellationToken stop,
            long budget = 8 * 1024 * 1024) =>
            StreamSessionArchive.StartKotlinSqliteRecording(read, folder, metadata, interval, budget, stop)
                ?? throw new InvalidOperationException("Missing recording handle.");

        if (StreamSessionArchive.StartKotlinSqliteRecording(() => null, folder, metadata) != null ||
            Directory.Exists(folder))
            throw new InvalidOperationException("An unavailable publisher created a recording.");
        try
        {
            Start(() => throw new InvalidDataException(), token);
            throw new InvalidOperationException("Initial callback failure was not synchronous.");
        }
        catch (InvalidDataException) { }
        try
        {
            Start(() => sample, new CancellationToken(canceled: true));
            throw new InvalidOperationException("A pre-cancelled recording started.");
        }
        catch (OperationCanceledException) { }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var cancelled = Start(() => sample, stop.Token);
        var capped = Start(() => sample, token, budget: 4096);
        if (cancelled.Id == capped.Id || Open(cancelled.Id).Id != cancelled.Id || Open(capped.Id).Id != capped.Id)
            throw new InvalidOperationException("Concurrent logs must expose their own live IDs.");
        stop.Cancel();
        var finished = await cancelled.Completion.WaitAsync(token);
        if (finished.Id != cancelled.Id || finished.Limited ||
            Open(finished.Id).GetSummary() is not { HasEndRecord: true, Status: "interrupted", SampleCount: > 0 })
            throw new InvalidOperationException("Cancellation did not finalize the active recording.");

        int calls = 0;
        var failed = Start(() => ++calls == 1 ? sample : throw new InvalidDataException("callback"), token);
        try
        {
            await failed.Completion.WaitAsync(token);
            throw new InvalidOperationException("Callback failure was not propagated.");
        }
        catch (InvalidDataException error) when (error.Message == "callback") { }
        if (Open(failed.Id).GetSummary() is not { HasEndRecord: false, Status: "interrupted", SampleCount: 1 })
            throw new InvalidOperationException("A callback error lost the committed sample.");

        // Use an existing file as the directory to force an initialization failure.
        var invalid = StreamSessionArchive.StartKotlinSqliteRecording(() => sample, PathFor(cancelled.Id), metadata)!;
        try
        {
            await invalid.Completion.WaitAsync(token);
            throw new InvalidOperationException("Setup failure was not propagated.");
        }
        catch (IOException) { }

        var result = await capped.Completion.WaitAsync(token);
        var log = Open(capped.Id);
        if (result.Id != capped.Id || !result.Limited ||
            log.GetSummary() is not { HasEndRecord: true, Limited: true, Status: "interrupted" } ||
            log.GetEvents() is not [{ Name: "recording_limit" }])
            throw new InvalidOperationException("A full log must finish without disconnecting the publisher.");

        // The original overload continues taking samples after the cap until the publisher stops.
        int remaining = 12;
        var legacy = await StreamSessionArchive.RecordKotlinSqliteAsync(
            () => remaining-- > 0 ? sample : null, folder, metadata, interval, 4096, token);
        if (remaining != -1 || legacy == null || Open(legacy.Value).GetSummary() is not
            { HasEndRecord: true, Limited: true, Status: "disconnected" })
            throw new InvalidOperationException("Legacy cap handling changed.");
        Console.WriteLine("PASS: SQLite live IDs, cancellation, failures and payload limits");
    }
}
