using System.Text;
using System.Text.Json;
using HaishinKit.Mixer;

namespace HaishinKit.Streaming;

/// <summary>Connection settings that are not persisted in the C# diagnostic archive.</summary>
public sealed record KotlinRecordingMetadata(string Protocol, string VideoCodec, string AudioCodec, int TargetVideoBitrate);

public sealed partial class StreamSessionArchive
{
    /// <summary>Exports a completed C# recording as a Kotlin v1 SQLite recording.</summary>
    /// <remarks>Place the file in a Kotlin recording store under the recording ID in hyphenated UUID format,
    /// followed by .sqlite. The metadata describes the recording and is constant throughout the export.
    /// The Kotlin format requires numeric transfer totals and bitrates. C# uses native SRT transport counters
    /// when present and otherwise uses available transport totals and sampled media interval rates. Unknown
    /// required counters become zero. The timeline uses elapsed time from the recording start. A recorded
    /// closure does not identify whether a client requested the stop.</remarks>
    public Task ExportKotlinSqliteAsync(Guid id, string destinationPath, KotlinRecordingMetadata metadata,
        CancellationToken cancellation = default)
    {
        ValidateKotlinMetadata(metadata);

        return WriteSqliteAsync(destinationPath, database => WriteKotlinRecordingAsync(database, id, metadata,
            cancellation), cancellation);
    }

    private async Task WriteKotlinRecordingAsync(SqliteDatabase database, Guid id, KotlinRecordingMetadata metadata,
        CancellationToken cancellation)
    {
        var summary = await GetSummaryAsync(id, cancellation).ConfigureAwait(false);
        long origin = (summary.StartedAt ?? throw new InvalidDataException("The diagnostic recording is empty."))
            .ToUnixTimeMilliseconds();
        var writer = new KotlinRecordingWriter(id, metadata, origin);
        writer.Initialize(database);
        await foreach (var row in ReadRowsAsync(id, cancellation).ConfigureAwait(false))
            writer.Append(database, row.Entry, ToNanoseconds(row.Elapsed));
        writer.Complete(database, ToNanoseconds(summary.Duration), summary.Limited);
    }

    private static void ValidateKotlinMetadata(KotlinRecordingMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentException.ThrowIfNullOrWhiteSpace(metadata.Protocol);
        ArgumentException.ThrowIfNullOrWhiteSpace(metadata.VideoCodec);
        ArgumentException.ThrowIfNullOrWhiteSpace(metadata.AudioCodec);
        ArgumentOutOfRangeException.ThrowIfNegative(metadata.TargetVideoBitrate);
    }

    private sealed class KotlinRecordingWriter(Guid id, KotlinRecordingMetadata metadata, long origin,
        long maximumPayloadBytes = long.MaxValue)
    {
        private const int FooterBudget = 1024;
        private readonly string recordingId = id.ToString("D");
        private readonly string recording = SqliteText(id.ToString("D"));
        private readonly Dictionary<long, KotlinAttempt> attempts = new();
        private readonly KotlinAttempt firstAttempt = new();
        private KotlinAttempt? activeAttempt;
        private KotlinAttempt? latestAttempt;
        private KotlinAttempt? unidentified;
        private bool firstAttemptAssigned;
        private long storedBytes;
        private long samples;
        private double bitrateSum;
        private double peak;

        internal bool Limited { get; private set; }

        internal void Initialize(SqliteDatabase database)
        {
            database.Execute("PRAGMA user_version = 1;" +
                "CREATE TABLE recordings (recording_id TEXT PRIMARY KEY, started_at_ms INTEGER NOT NULL, " +
                "protocol TEXT NOT NULL, video_codec TEXT NOT NULL, audio_codec TEXT NOT NULL, " +
                "status TEXT NOT NULL DEFAULT 'interrupted', duration_ms INTEGER NOT NULL DEFAULT 0, " +
                "sample_count INTEGER NOT NULL DEFAULT 0, bitrate_sum REAL NOT NULL DEFAULT 0, " +
                "peak_bitrate REAL NOT NULL DEFAULT 0, stored_bytes INTEGER NOT NULL DEFAULT 0, limited INTEGER NOT NULL DEFAULT 0);" +
                "CREATE TABLE records (sequence INTEGER PRIMARY KEY AUTOINCREMENT, " +
                "recording_id TEXT NOT NULL REFERENCES recordings(recording_id) ON DELETE CASCADE, " +
                "attempt_id TEXT NOT NULL, record_type TEXT NOT NULL, elapsed_ns INTEGER NOT NULL, timestamp_ms INTEGER NOT NULL, " +
                "send_bitrate REAL, payload_json TEXT NOT NULL);" +
                "CREATE INDEX records_timeline ON records(recording_id, elapsed_ns, sequence);");
            database.Execute(FormattableString.Invariant(
                $"INSERT INTO recordings (recording_id,started_at_ms,protocol,video_codec,audio_codec) VALUES ({recording},{origin},{SqliteText(metadata.Protocol)},{SqliteText(metadata.VideoCodec)},{SqliteText(metadata.AudioCodec)});"));

            Write(database, "start", firstAttempt.Id, 0, new()
            {
                ["id"] = recordingId, ["startedAtMillis"] = origin, ["protocol"] = metadata.Protocol,
                ["videoCodec"] = metadata.VideoCodec, ["audioCodec"] = metadata.AudioCodec,
                ["targetVideoBitrate"] = metadata.TargetVideoBitrate
            });
            if (storedBytes > maximumPayloadBytes - FooterBudget)
                throw new InvalidDataException("The Kotlin recording metadata exceeds its byte limit.");
            UpdateSummary(database, 0, "interrupted", false);
        }

        internal void Append(SqliteDatabase database, JsonElement entry, long elapsed, int? observedVideoTarget = null)
        {
            string? type = entry.GetProperty("Type").GetString();
            if (type is not ("statistics" or "lifecycle"))
                return;

            string? kind = type == "lifecycle" ? entry.GetProperty("Kind").GetString() : null;
            KotlinAttempt attempt = ResolveAttempt(ReadAttempt(entry), kind);
            if (type == "statistics")
            {
                var connection = entry.GetProperty("Statistics").Deserialize<ConnectionStatistics>()
                    ?? throw new JsonException("The recording has an empty statistics sample.");
                bool? publishing = entry.TryGetProperty("Mode", out var mode) ? mode.GetString() switch
                {
                    nameof(StreamSessionMode.Publish) => true,
                    nameof(StreamSessionMode.Playback) => false,
                    _ => null
                } : null;
                attempt.Publishing = publishing ?? attempt.Publishing;
                attempt.Started = true;
                if (!attempt.Closed)
                    latestAttempt = activeAttempt = attempt;
                var statistics = KotlinStatistics(connection, attempt.Publishing, elapsed) with
                {
                    Encoding = ReadKotlinEncoding(entry)
                };
                if (TryInsert(database, "sample", attempt.Id, elapsed, new()
                {
                    ["elapsedMillis"] = elapsed / 1_000_000,
                    ["targetVideoBitrate"] = observedVideoTarget is > 0 ? observedVideoTarget.Value : metadata.TargetVideoBitrate,
                    ["statistics"] = statistics
                }, statistics.SendBitrate))
                {
                    samples++;
                    bitrateSum += statistics.SendBitrate;
                    peak = Math.Max(peak, statistics.SendBitrate);
                }
            }
            else if (type == "lifecycle")
            {
                string? reason = entry.TryGetProperty("Error", out var error) ? error.GetString() : null;
                bool hasError = !string.IsNullOrEmpty(reason);
                if (reason is not { Length: > 0 and <= 128 } ||
                    reason.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '.' or '-')))
                    reason = null;
                TrackLifecycle(attempt, kind, hasError);
                string name = kind switch
                {
                    "ConnectionAttempt" => "connection_attempt",
                    "PublishStarted" => "publish_started",
                    "PlaybackStarted" => "playback_started",
                    "SessionClosed" => "disconnected",
                    "RecordingLimit" => "recording_limit",
                    _ => kind ?? "unknown"
                };
                TryInsert(database, "event", attempt.Id, elapsed, new() { ["event"] = name, ["reason"] = reason });
            }
        }

        internal void TrackLimitedLifecycle(JsonElement entry)
        {
            if (entry.GetProperty("Type").GetString() != "lifecycle")
                return;

            string? kind = entry.GetProperty("Kind").GetString();
            bool hasError = entry.TryGetProperty("Error", out var error) && !string.IsNullOrEmpty(error.GetString());
            TrackLimitedLifecycle(ReadAttempt(entry), kind, hasError);
        }

        internal void TrackLimitedLifecycle(long? number, string? kind, bool hasError)
        {
            if (number is long known && latestAttempt?.Number is long previous && known < previous)
                return;

            // After the payload cap, keep only the current attempt and its disposition.
            var attempt = latestAttempt is { } latest && latest.Number == number
                ? latest
                : new KotlinAttempt { Number = number };
            TrackLifecycle(attempt, kind, hasError);
        }

        private void TrackLifecycle(KotlinAttempt attempt, string? kind, bool hasError)
        {
            switch (kind)
            {
                case "ConnectionAttempt":
                    latestAttempt = activeAttempt = attempt;
                    attempt.Began = true;
                    break;
                case "PublishStarted":
                case "PlaybackStarted":
                    latestAttempt = activeAttempt = attempt;
                    attempt.Started = true;
                    attempt.Publishing = kind == "PublishStarted";
                    break;
                case "SessionClosed":
                    if (activeAttempt is null || activeAttempt == attempt)
                    {
                        latestAttempt = attempt;
                        activeAttempt = null;
                    }
                    attempt.Closed = true;
                    attempt.Failed = attempt.Began && !attempt.Started && hasError;
                    break;
            }
        }

        internal void UpdateLiveSummary(SqliteDatabase database, long elapsed) =>
            UpdateSummary(database, elapsed, "interrupted", Limited);

        internal void Complete(SqliteDatabase database, long duration, bool limited)
        {
            string status = latestAttempt switch
            {
                { Closed: true, Failed: true } => "failed",
                { Closed: true, Started: true } => "disconnected",
                _ => "interrupted"
            };
            Write(database, "end", latestAttempt?.Id ?? firstAttempt.Id, duration, new()
            {
                ["status"] = status, ["elapsedMillis"] = duration / 1_000_000, ["sampleCount"] = samples,
                ["averageSendBitrate"] = samples > 0 ? bitrateSum / samples : null,
                ["peakSendBitrate"] = samples > 0 ? peak : null, ["limited"] = limited
            });
            UpdateSummary(database, duration, status, limited);
        }

        private void UpdateSummary(SqliteDatabase database, long duration, string status, bool limited)
        {
            database.Execute(FormattableString.Invariant(
                $"UPDATE recordings SET status={SqliteText(status)},duration_ms={duration / 1_000_000},sample_count={samples},bitrate_sum={bitrateSum:R},peak_bitrate={peak:R},stored_bytes={storedBytes},limited={(limited ? 1 : 0)} WHERE recording_id={recording};"));
        }

        private bool TryInsert(SqliteDatabase database, string type, Guid attempt, long elapsed,
            Dictionary<string, object?> payload, double? rate = null) =>
            !Limited && Write(database, type, attempt, elapsed, payload, rate, budgeted: true);

        private KotlinAttempt ResolveAttempt(long? number, string? kind)
        {
            if (number is long known && attempts.TryGetValue(known, out var identified))
                return identified;
            if (kind != "ConnectionAttempt" && activeAttempt is { } current &&
                (number is null || current.Number is null))
            {
                if (number is long explicitNumber)
                {
                    current.Number = explicitNumber;
                    attempts.Add(explicitNumber, current);
                }
                return current;
            }
            if (number is null && kind == "RecordingLimit")
                return latestAttempt ?? firstAttempt;
            if (number is null && kind != "ConnectionAttempt" && latestAttempt is not null &&
                kind is not ("PublishStarted" or "PlaybackStarted"))
                return unidentified ??= new();

            var created = firstAttemptAssigned ? new() : firstAttempt;
            firstAttemptAssigned = true;
            created.Number = number;
            if (number is long newNumber)
                attempts.Add(newNumber, created);
            return created;
        }

        private bool Write(SqliteDatabase database, string type, Guid attempt, long elapsed, Dictionary<string, object?> payload, double? rate = null, bool budgeted = false)
        {
            long timestamp = origin + elapsed / 1_000_000;
            payload["format"] = "com.haishinkit.stream-session-recording";
            payload["schemaVersion"] = 1;
            payload["type"] = type;
            payload["recordingId"] = recordingId;
            payload["attemptId"] = attempt;
            payload["recordedAtMillis"] = timestamp;
            payload["elapsedNanos"] = elapsed;
            string json = JsonSerializer.Serialize(payload, KotlinJson);
            long bytes = Encoding.UTF8.GetByteCount(json) + 1L;
            if (budgeted && bytes > maximumPayloadBytes - FooterBudget - storedBytes)
            {
                Limited = true;
                attempts.Clear();
                unidentified = null;
                Write(database, "event", attempt, elapsed, new() { ["event"] = "recording_limit" });
                return false;
            }
            if (bytes > maximumPayloadBytes - storedBytes)
                throw new InvalidDataException("The Kotlin recording payload exceeds its byte limit.");
            storedBytes += bytes;
            string bitrate = rate?.ToString("R", System.Globalization.CultureInfo.InvariantCulture) ?? "NULL";
            database.Execute(FormattableString.Invariant(
                $"INSERT INTO records (recording_id,attempt_id,record_type,elapsed_ns,timestamp_ms,send_bitrate,payload_json) VALUES ({recording},'{attempt:D}','{type}',{elapsed},{timestamp},{bitrate},{SqliteText(json)});"));
            return true;
        }
    }

    private static readonly JsonSerializerOptions KotlinJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private static long ToNanoseconds(TimeSpan elapsed) => checked(elapsed.Ticks * 100);

    private sealed class KotlinAttempt
    {
        public Guid Id { get; } = Guid.NewGuid();
        public long? Number { get; set; }
        public bool? Publishing { get; set; }
        public bool Began { get; set; }
        public bool Started { get; set; }
        public bool Closed { get; set; }
        public bool Failed { get; set; }
    }

    private sealed record KotlinSample(long TimestampNanos, long TotalBytesSent, long TotalBytesReceived,
        double SendBitrate, double ReceiveBitrate, long? QueuedSendBytes = null, double? RoundTripTimeMillis = null,
        long? EstimatedAvailableBitrate = null, long? TotalPacketsSent = null, long? TotalPacketsReceived = null,
        long? TotalPacketsLostOnSend = null, long? TotalPacketsLostOnReceive = null, long? TotalPacketsRetransmitted = null,
        double? SendBufferDurationMillis = null, string? TransportLayer = null, long? RoundTripTimeAgeMillis = null,
        long? VideoPacketsLost = null, double? VideoPacketLossFraction = null, double? VideoJitterMillis = null,
        long? ReceiverReportAgeMillis = null, long? EstimatedAvailableBitrateAgeMillis = null,
        KotlinEncoding? Encoding = null);

    private sealed record KotlinEncoding(int ConfiguredVideoBitrate, int ConfiguredAudioBitrate,
        int EncoderVideoTargetBitrate, KotlinEncoderCounters? Audio, KotlinEncoderCounters? Video);

    private sealed record KotlinEncoderCounters(long Generation, long TotalBytes, long TotalOutputBuffers,
        double? Bitrate, double? OutputsPerSecond, double? IntervalMillis);

    private static KotlinEncoding? ReadKotlinEncoding(JsonElement entry)
    {
        if (!entry.TryGetProperty("Media", out var media) || media.ValueKind != JsonValueKind.Object ||
            !media.TryGetProperty("Encoding", out var encoding) || encoding.ValueKind != JsonValueKind.Object ||
            !encoding.TryGetProperty(nameof(MixerEncodingStatistics.VideoBitrate), out _) ||
            !encoding.TryGetProperty(nameof(MixerEncodingStatistics.AudioBitrate), out _) ||
            encoding.Deserialize<MixerEncodingStatistics>() is not
                { VideoBitrate: >= 0, AudioBitrate: >= 0, EncoderVideoTargetBitrate: >= 0 and int target } sample)
            return null;

        return new(sample.VideoBitrate, sample.AudioBitrate, target,
            EncoderCounters(sample.AudioGeneration, sample.Total.AudioBytes, sample.Total.AudioUnits,
                sample.Interval.AudioBytes, sample.Interval.AudioUnits, sample.IntervalDuration),
            EncoderCounters(sample.VideoGeneration, sample.Total.VideoBytes, sample.Total.VideoUnits,
                sample.Interval.VideoBytes, sample.Interval.VideoUnits, sample.IntervalDuration));
    }

    private static KotlinEncoderCounters? EncoderCounters(long? generation, long totalBytes, long totalUnits,
        long intervalBytes, long intervalUnits, TimeSpan interval)
    {
        if (generation is not long id || totalBytes < 0 || totalUnits < 0)
            return null;
        if (interval <= TimeSpan.Zero || intervalBytes < 0 || intervalUnits < 0)
            return new(id, totalBytes, totalUnits, null, null, null);
        return new(id, totalBytes, totalUnits, intervalBytes * 8d / interval.TotalSeconds,
            intervalUnits / interval.TotalSeconds, interval.TotalMilliseconds);
    }

    private static KotlinSample KotlinStatistics(ConnectionStatistics connection, bool? publishing, long elapsed)
    {
        if (connection.Srt is { } srt)
            return new(elapsed, (long)Math.Min(srt.Total.BytesSent, long.MaxValue),
                (long)Math.Min(srt.Total.BytesReceived, long.MaxValue),
                Positive(srt.SendMegabitsPerSecond * 1_000_000), Positive(srt.ReceiveMegabitsPerSecond * 1_000_000),
                srt.SendBuffer?.Bytes, Positive(srt.RoundTripTime.TotalMilliseconds),
                srt.EstimatedBandwidthMegabitsPerSecond * 1_000_000 is >= 1 and < long.MaxValue and double estimate
                    ? (long)estimate : null,
                srt.Total.PacketsSent, srt.Total.PacketsReceived, srt.Total.SendLoss, srt.Total.ReceiveLoss,
                srt.Total.Retransmitted, srt.SendBuffer?.Duration.TotalMilliseconds, "srt_transport");

        long bytes = SaturatedSum(connection.Total.AudioBytes, connection.Total.VideoBytes);
        double mediaBitrate = connection.IntervalDuration > TimeSpan.Zero
            ? ((double)connection.Interval.AudioBytes + connection.Interval.VideoBytes) * 8 /
                connection.IntervalDuration.TotalSeconds : 0;
        var audio = connection.AudioRtp;
        var video = connection.VideoRtp;
        var videoReport = video?.ReceiverReport;
        var audioReport = audio?.ReceiverReport;
        var roundTripReport = videoReport?.RoundTripTime is not null ? videoReport :
            audioReport?.RoundTripTime is not null ? audioReport : null;
        bool hasRtp = audio is not null || video is not null;
        return new(elapsed, connection.TransportBytesSent ?? (publishing == true ? bytes : 0),
            connection.TransportBytesReceived ?? (publishing == false ? bytes : 0),
            publishing == true ? Positive(mediaBitrate) : 0, publishing == false ? Positive(mediaBitrate) : 0,
            RoundTripTimeMillis: roundTripReport?.RoundTripTime?.TotalMilliseconds,
            EstimatedAvailableBitrate: connection.ReceiverEstimatedBitrate,
            TotalPacketsSent: hasRtp ? SaturatedSum(audio?.TotalPacketsSent ?? 0, video?.TotalPacketsSent ?? 0) : null,
            TotalPacketsReceived: hasRtp ? SaturatedSum(audio?.TotalPacketsReceived ?? 0, video?.TotalPacketsReceived ?? 0) : null,
            RoundTripTimeAgeMillis: Milliseconds(roundTripReport?.Age),
            VideoPacketsLost: videoReport?.CumulativePacketsLost,
            VideoPacketLossFraction: videoReport?.LossFraction,
            VideoJitterMillis: videoReport?.Jitter.TotalMilliseconds,
            ReceiverReportAgeMillis: Milliseconds((videoReport ?? audioReport)?.Age),
            EstimatedAvailableBitrateAgeMillis: Milliseconds(connection.ReceiverEstimateAge));
    }

    private static long? Milliseconds(TimeSpan? duration) =>
        duration is { Ticks: >= 0 } value ? value.Ticks / TimeSpan.TicksPerMillisecond : null;

    private static long SaturatedSum(long first, long second) =>
        Math.Max(first, 0) + Math.Min(Math.Max(second, 0), long.MaxValue - Math.Max(first, 0));

    private static double Positive(double value) => double.IsFinite(value) ? Math.Max(value, 0) : 0;
}
