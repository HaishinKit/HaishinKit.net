using System.Diagnostics;
using HaishinKit.Mixer;

namespace HaishinKit.Streaming;

/// <summary>Optional upstream statistics for a shared session.</summary>
public sealed record StreamSessionMediaStatistics(
    IReadOnlyList<MixerTrackCaptureStatistics>? Capture = null, MixerEncodingStatistics? Encoding = null);

/// <summary>One on-demand sample of an open session and its optional media pipeline.</summary>
public sealed record StreamSessionStatisticsSnapshot(ConnectionStatistics Connection, StreamSessionMediaStatistics? Media)
{
    /// <summary>The publishing or playback connection attempt that supplied this snapshot.</summary>
    public long? Attempt { get; init; }
}

public sealed partial class StreamSession
{
    private readonly object statisticsSamplingGate = new();
    private Func<bool, StreamSessionMediaStatistics?>? mediaStatisticsSource;

    /// <summary>Sets the optional upstream statistics source for future connection attempts.</summary>
    /// <remarks>Set while closed. The callback receives the requested interval reset and may be called from
    /// a background recorder thread. It must be safe to invoke concurrently with capture, encoding and close,
    /// and should return snapshots of the media feeding this session. Return null for unavailable media.
    /// Avoid recursively requesting combined statistics from this session. The session does not own
    /// the source or its resources.</remarks>
    public void SetMediaStatisticsSource(Func<bool, StreamSessionMediaStatistics?>? source)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (current is not null)
                throw new InvalidOperationException("The media statistics source can only be configured while closed.");
            mediaStatisticsSource = source;
        }
    }

    // Copy the applied value on the encoder thread. Statistics may be read from any thread.
    internal void ReportVideoTargetBitrate(int bitrate)
    {
        lock (gate)
        {
            if (current is { } attempt && state == StreamSessionReadyState.Open)
                attempt.EncoderVideoTargetBitrate = bitrate;
        }
    }

    /// <summary>Samples the active connection and its optional capture and encoder statistics.</summary>
    /// <remarks>Returns null when connection statistics are unavailable. Reset advances the shared sampling
    /// interval of each available source. Combined reads are serialized. Transport-only reads can independently
    /// reset the transport interval. For publishing, non-empty encoded samples submitted to the transport
    /// are counted even when the transport does not forward them. A supplied encoding snapshot takes precedence.
    /// A failing upstream callback is traced; automatic counters remain available.
    /// The callback executes outside the lifecycle lock and may finish while the connection closes.
    /// Snapshots from a closed or superseded attempt are discarded.</remarks>
    public StreamSessionStatisticsSnapshot? GetStatisticsSnapshot(bool resetInterval = false) =>
        SampleStatistics(resetInterval).Snapshot;

    /// <summary>Samples the active session, optionally retaining media statistics during SRT counter gaps.</summary>
    /// <remarks>With <paramref name="includeUnavailableSrt"/> enabled, an open SRT attempt with missing
    /// native counters returns a snapshot with Connection.IsSrt set and Connection.Srt null. An interval
    /// reset still advances the available media counters. Returns null for a closed or superseded attempt
    /// or a transport without a statistics source.</remarks>
    public StreamSessionStatisticsSnapshot? GetStatisticsSnapshot(bool resetInterval, bool includeUnavailableSrt) =>
        SampleStatistics(resetInterval, includeUnavailableSrt).Snapshot;

    internal (StreamSessionStatisticsSnapshot? Snapshot, long Timestamp, DateTimeOffset At) SampleStatistics(
        bool resetInterval, bool includeUnavailableSrt = false)
    {
        lock (statisticsSamplingGate)
        {
            Attempt? attempt;
            ConnectionStatistics? connection;
            ConnectionStatistics? encoded;
            long timestamp;
            DateTimeOffset at;
            Func<bool, StreamSessionMediaStatistics?>? source;
            lock (gate)
            {
                attempt = current;
                connection = ReadConnectionStatistics(resetInterval, includeUnavailableSrt);
                if (connection is null)
                    return default;
                timestamp = Stopwatch.GetTimestamp();
                at = DateTimeOffset.UtcNow;
                encoded = format is not null ? attempt?.Encoded.Read(resetInterval) : null;
                source = mediaStatisticsSource;
            }

            StreamSessionMediaStatistics? media;
            try
            {
                media = source?.Invoke(resetInterval);
                if (media?.Capture is { } capture)
                    media = media with { Capture = Array.AsReadOnly(capture.ToArray()) };
            }
            catch (Exception error)
            {
                Trace.TraceWarning("Stream session media statistics failed: {0}", error.GetType().Name);
                media = null;
            }

            lock (gate)
            {
                if (state != StreamSessionReadyState.Open || !ReferenceEquals(attempt, current) ||
                    attempt is not { Stop.Task.IsCompleted: false, TransportCompletion.IsCompleted: false })
                    return default;

                if (format is not null && encoded is { } counters && media?.Encoding is null)
                {
                    media = new(media?.Capture, new MixerEncodingStatistics(
                        format.VideoBitrate, format.AudioBitrate,
                        counters.Total, counters.Interval, counters.IntervalDuration)
                    {
                        EncoderVideoTargetBitrate = attempt.EncoderVideoTargetBitrate
                    });
                }
                return (new(connection, media) { Attempt = attempt.Number }, timestamp, at);
            }
        }
    }
}
