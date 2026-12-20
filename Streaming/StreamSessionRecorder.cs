using System.Diagnostics;
using System.Collections.Concurrent;
using System.Text.Json;

namespace HaishinKit.Streaming;

/// <summary>Records live lifecycle events and session statistics as newline-delimited JSON.</summary>
public static class StreamSessionRecorder
{
    /// <summary>Records until cancellation. The caller owns the session and writer.</summary>
    /// <remarks>Attach before connecting. Each periodic sample advances the session's shared interval
    /// baseline. Use one recorder per session. Returned task faults if writing fails.</remarks>
    public static Task RecordAsync(StreamSession session, TextWriter writer, TimeSpan? interval = null,
        CancellationToken cancellation = default) =>
        RecordAsync(session, writer, interval, resetInterval: true, cancellation);

    internal static async Task RecordAsync(StreamSession session, TextWriter writer, TimeSpan? interval,
        bool resetInterval, CancellationToken cancellation, long? startTimestamp = null,
        Func<string, Task>? writeLifecycleAsync = null, Action<StreamSessionRecordedSample?>? onTick = null,
        Action? onStart = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(writer);
        var period = interval ?? TimeSpan.FromSeconds(1);
        if (period < TimeSpan.FromMilliseconds(100))
            throw new ArgumentOutOfRangeException(nameof(interval));

        writeLifecycleAsync ??= writer.WriteLineAsync;
        using var timer = new PeriodicTimer(period);
        long started = startTimestamp ?? Stopwatch.GetTimestamp();
        var events = new ConcurrentQueue<(DateTimeOffset At, TimeSpan Elapsed, StreamSessionEvent Event)>();
        var gate = new object();
        bool detached = false;
        void OnLifecycleChanged(object? sender, StreamSessionEvent entry)
        {
            lock (gate)
            {
                if (!detached)
                    events.Enqueue((DateTimeOffset.UtcNow, Stopwatch.GetElapsedTime(started), entry));
            }
        }

        async Task WriteEventsAsync()
        {
            while (events.TryDequeue(out var entry))
            {
                var data = new { Type = "lifecycle", entry.At, ElapsedTicks = entry.Elapsed.Ticks, Kind = entry.Event.Kind.ToString(),
                    entry.Event.Attempt, State = entry.Event.ReadyState.ToString(), Error = entry.Event.Error?.GetType().FullName };
                await writeLifecycleAsync(JsonSerializer.Serialize(data)).ConfigureAwait(false);
            }
        }

        session.LifecycleChanged += OnLifecycleChanged;
        try
        {
            onStart?.Invoke();
            while (await timer.WaitForNextTickAsync(cancellation).ConfigureAwait(false))
            {
                await WriteEventsAsync().ConfigureAwait(false);
                var (snapshot, sampledAt, wallTime) = session.SampleStatistics(resetInterval);
                StreamSessionRecordedSample? recordedSample = null;
                if (snapshot is { } sample)
                {
                    var elapsed = Stopwatch.GetElapsedTime(started, sampledAt);
                    var data = new DiagnosticSample(wallTime, elapsed.Ticks, sample.Attempt,
                        session.Mode.ToString(), sample.Connection, sample.Media);
                    await writer.WriteLineAsync(JsonSerializer.Serialize(data)).ConfigureAwait(false);
                    if (onTick is not null)
                        recordedSample = new(wallTime, elapsed, sample.Connection)
                        {
                            Attempt = sample.Attempt,
                            Media = sample.Media
                        };
                }
                await writer.FlushAsync().ConfigureAwait(false);
                onTick?.Invoke(recordedSample);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // Finish writing events already observed before detaching.
        }
        finally
        {
            session.LifecycleChanged -= OnLifecycleChanged;
            lock (gate)
                detached = true;
        }

        await WriteEventsAsync().ConfigureAwait(false);
        await writer.FlushAsync().ConfigureAwait(false);
    }

    private sealed record DiagnosticSample(DateTimeOffset At, long ElapsedTicks, long? Attempt, string Mode,
        ConnectionStatistics Statistics,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        StreamSessionMediaStatistics? Media)
    {
        [System.Text.Json.Serialization.JsonPropertyOrder(-1)]
        public string Type => "statistics";
    }
}
