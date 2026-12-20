using System.Diagnostics;

namespace HaishinKit.Streaming;

/// <summary>Payload accepted by the publisher, excluding protocol overhead. Units are video pictures
/// or audio packets. Rates and mean encoder time cover the interval since the last reset.
/// Dropped counts rejected packets and inputs skipped after a local encoder failure.</summary>
public readonly record struct StreamTrackStatistics(bool IsVideo, byte TrackId, int TargetBitrate,
    long Units, long Bytes, long Dropped, double UnitsPerSecond, double BitsPerSecond,
    double MeanEncodeMilliseconds, long GpuInputs, string? Failure);

internal sealed class TrackMeter(bool video, byte id, int bitrate)
{
    private long units, bytes, drops, elapsed, calls, gpuInputs;
    private long start = Stopwatch.GetTimestamp(), lastUnits, lastBytes, lastElapsed, lastCalls;
    public volatile int Target = bitrate;
    public volatile string? Failure;

    public void Sent(int length)
    {
        lock (this)
        {
            bytes += length;
            units++;
        }
    }
    public void Drop() => Interlocked.Increment(ref drops);
    public void Encoded(long begin, bool gpu = false)
    {
        long duration = Stopwatch.GetTimestamp() - begin;
        lock (this)
        {
            elapsed += duration;
            calls++;
            if (gpu) gpuInputs++;
        }
    }

    public StreamTrackStatistics Read(bool reset)
    {
        lock (this)
        {
            long now = Stopwatch.GetTimestamp();
            double seconds = Math.Max(1, now - start) / (double)Stopwatch.Frequency;
            var result = new StreamTrackStatistics(video, id, Target, units, bytes, Volatile.Read(ref drops),
                (units - lastUnits) / seconds, (bytes - lastBytes) * 8.0 / seconds,
                (elapsed - lastElapsed) * 1000.0 / Stopwatch.Frequency / Math.Max(1, calls - lastCalls),
                gpuInputs, Failure);
            if (reset) (start, lastUnits, lastBytes, lastElapsed, lastCalls) = (now, units, bytes, elapsed, calls);
            return result;
        }
    }
}

internal sealed class TrackMeters
{
    private readonly Dictionary<int, TrackMeter> tracks = [];
    public TrackMeter this[bool video, byte id] => tracks[(video ? 256 : 0) + id];

    public TrackMeters(StreamPublishFormat format)
    {
        tracks.Add(256, new(true, 0, format.VideoBitrate));
        foreach (var video in format.AdditionalVideoTracks)
            tracks.Add(256 + video.TrackId, new(true, video.TrackId, video.Bitrate));
        tracks.Add(0, new(false, 0, format.AudioBitrate));
        foreach (var audio in format.AdditionalAudioTracks)
            tracks.Add(audio.TrackId, new(false, audio.TrackId, audio.Bitrate));
    }

    public StreamTrackStatistics[] Snapshot(bool reset)
    {
        var result = new StreamTrackStatistics[tracks.Count];
        int index = 0;
        foreach (var meter in tracks.Values) result[index++] = meter.Read(reset);
        return result;
    }
}
