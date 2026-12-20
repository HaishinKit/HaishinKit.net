using System.Diagnostics;

namespace HaishinKit.Streaming;

/// <summary>Encoded media counters. Units are RTMP audio/video messages (including configuration)
/// or encoded WebRTC samples, not RTP packets or decoded frames.</summary>
public readonly record struct MediaTraffic(long AudioBytes, long VideoBytes, long AudioUnits, long VideoUnits);

/// <summary>The latest incoming RTCP report block for a local RTP source.</summary>
/// <param name="LossFraction">Reported loss in the range 0 to 255/256.</param>
/// <param name="CumulativePacketsLost">Signed cumulative loss reported by the remote receiver.</param>
/// <param name="Jitter">Interarrival jitter converted using the RTP clock rate.</param>
/// <param name="RoundTripTime">RTT from a matching sender report, if available.</param>
/// <param name="Age">Time since the report arrived.</param>
public readonly record struct RtcpReceptionReport(double LossFraction, int CumulativePacketsLost,
    TimeSpan Jitter, TimeSpan? RoundTripTime, TimeSpan Age);

/// <summary>RTP packets at the media transport, including retransmissions. Intervals use the
/// connection statistics reset cadence. Receiver reports are independent of interval resets.</summary>
public readonly record struct RtpTrackStatistics(long TotalPacketsSent, long TotalPacketsReceived,
    long IntervalPacketsSent, long IntervalPacketsReceived, RtcpReceptionReport? ReceiverReport);

/// <summary>On-demand cumulative and interval counters for one connection and media direction.
/// RTMP transport bytes include chunk headers and control messages, excluding the handshake and TLS overhead.</summary>
public sealed partial record ConnectionStatistics(MediaTraffic Total, MediaTraffic Interval, TimeSpan IntervalDuration,
    long? TransportBytesSent = null, long? TransportBytesReceived = null)
{
    public long? ReceiveQueueDrops { get; init; }
    public long? ReceiverEstimatedBitrate { get; init; }
    public TimeSpan? ReceiverEstimateAge { get; init; }
    /// <summary>Audio RTP statistics, when supported by the active WebRTC transport.</summary>
    public RtpTrackStatistics? AudioRtp { get; init; }
    /// <summary>Video RTP statistics, when supported by the active WebRTC transport.</summary>
    public RtpTrackStatistics? VideoRtp { get; init; }
}

public interface IConnectionStatisticsSource
{
    /// <summary>Samples the counters. When requested, advances the baseline for the next interval.</summary>
    ConnectionStatistics GetStatistics(bool resetInterval = false);
}

internal sealed class MediaTrafficCounter
{
    private readonly object gate = new();
    private MediaTraffic total;
    private MediaTraffic baseline;
    private long started = Stopwatch.GetTimestamp();

    public void Add(bool video, int bytes)
    {
        lock (gate)
        {
            total = video
                ? total with { VideoBytes = total.VideoBytes + bytes, VideoUnits = total.VideoUnits + 1 }
                : total with { AudioBytes = total.AudioBytes + bytes, AudioUnits = total.AudioUnits + 1 };
        }
    }

    public ConnectionStatistics Read(bool reset, long? sent = null, long? received = null)
    {
        lock (gate)
        {
            long now = Stopwatch.GetTimestamp();
            var interval = new MediaTraffic(total.AudioBytes - baseline.AudioBytes, total.VideoBytes - baseline.VideoBytes,
                total.AudioUnits - baseline.AudioUnits, total.VideoUnits - baseline.VideoUnits);
            var result = new ConnectionStatistics(total, interval, Stopwatch.GetElapsedTime(started, now), sent, received);
            if (reset)
            {
                baseline = total;
                started = now;
            }
            return result;
        }
    }
}
