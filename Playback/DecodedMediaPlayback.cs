using System.Diagnostics;
using System.Runtime.InteropServices;
using HaishinKit.Codecs;
using HaishinKit.Mixer.Screens;
using HaishinKit.Streaming;

namespace HaishinKit.Playback;

/// <summary>Schedules decoded video and PCM on a shared presentation timeline.</summary>
internal sealed class DecodedMediaPlayback(int sampleRate, int channels, TimeProvider time) : IDecodedAudioSink
{
    internal static readonly TimeSpan BufferTime = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan ShortQueueOverlap = TimeSpan.FromMilliseconds(40);
    private static readonly TimeSpan AudioIdle = TimeSpan.FromMilliseconds(150);
    private readonly object gate = new();
    private const int VideoCapacity = 24;
    private readonly PlaybackBuffer<ScreenFrame> video = new(VideoCapacity);
    // Windows video can trail PCM by 40 frames at 15 fps. Allow 3.84 s
    // of audio, bounded even at the shortest Opus packet size (2.5 ms).
    private const int AudioBlocks = 128;
    private static readonly TimeSpan WindowsAudioWindow = TimeSpan.FromMilliseconds(3840);
    private readonly PlaybackBuffer<short[]> audio = new(OperatingSystem.IsWindows() ? 1536 : AudioBlocks);
    private readonly MediaPlaybackClock clock = new();
    private TimeSpan? origin;
    private long clockStarted;
    private bool buffering = true;
    private ScreenFrame? shown;
    private long? audioStart;
    private long expectedSample;
    private bool managedAudioClock;
    private long lastAudioRequest;
    private TimeSpan lastAudioDuration;

    // Only the built-in decoders transfer exclusive ownership. Public callbacks, custom
    // factories and frames already handed to GetVideo must never be recycled.
    private readonly HashSet<ScreenFrame> owned = new(ReferenceEqualityComparer.Instance);
    private readonly Stack<byte[]> spare = new();
    private int pictureBytes;

    // Opt in only for a direct single-cast callback. Wrappers may keep the frame.
    internal static DecodedMediaPlayback? Receiver(VideoDecoderOutput? output) =>
        output?.Target is DecodedMediaPlayback sink && output == sink.QueueVideo ? sink : null;

    internal void QueueVideo(ScreenFrame frame, TimeSpan pts, TimeSpan duration) => AddVideo(pts, duration, frame);

    internal byte[] RentPicture(int length)
    {
        lock (gate)
        {
            if (length != pictureBytes)
            {
                spare.Clear();
                pictureBytes = length;
            }
            if (spare.TryPop(out var bytes)) return bytes;
        }
        return new byte[length];
    }

    private void Recycle(ScreenFrame? frame)
    {
        if (frame == null || !owned.Remove(frame) || spare.Count >= VideoCapacity ||
            (long)(spare.Count + 1) * pictureBytes > 48 * 1024 * 1024 ||
            !MemoryMarshal.TryGetArray(frame.Pixels, out var segment) ||
            segment.Array is not { } bytes || bytes.Length != pictureBytes) return;
        spare.Push(bytes);
    }

    private void Show(ScreenFrame next)
    {
        if (!ReferenceEquals(shown, next)) Recycle(shown);
        shown = next;
    }

    internal TimeSpan ObserverTimestampOffset { get; set; }
    internal Func<TimeSpan, TimeSpan>? MapObserverTimestamp { get; set; }
    private Func<IStreamPlaybackObserver?>? getObserver;
    internal Func<IStreamPlaybackObserver?>? GetObserver
    {
        set => Volatile.Write(ref getObserver, value);
    }

    private IStreamPlaybackObserver? observer;
    internal IStreamPlaybackObserver? Observer
    {
        get => Volatile.Read(ref observer);
        set => Volatile.Write(ref observer, value);
    }

    private IStreamPlaybackObserver? CurrentObserver => Volatile.Read(ref getObserver)?.Invoke() ?? Observer;

    public bool HasDecodedMedia
    {
        get { lock (gate) return origin.HasValue || (video.First.HasValue && audio.First.HasValue); }
    }

    internal (bool HasMedia, bool IsBuffering) GetReadiness()
    {
        lock (gate)
            return (origin.HasValue || (video.First.HasValue && audio.First.HasValue), buffering);
    }

    public bool IsBuffering
    {
        get { lock (gate) return buffering; }
    }

    public void NotifyInputStarted()
    {
        if (CurrentObserver is { } observer)
        {
            try { observer.OnInputStreamStarted(); }
            catch (Exception error) { Trace.TraceError("Playback input observer: {0}", error); }
        }
    }

    public void AddVideo(TimeSpan pts, TimeSpan duration, ScreenFrame frame, TimeSpan? observerPts = null) =>
        EnqueueVideo(pts, duration, frame, observerPts, false);

    internal void AddOwnedVideo(ScreenFrame frame, TimeSpan pts, TimeSpan duration) =>
        EnqueueVideo(pts, duration, frame, null, true);

    private void EnqueueVideo(TimeSpan pts, TimeSpan duration, ScreenFrame frame, TimeSpan? observerPts, bool transfer)
    {
        if (CurrentObserver is { } observer)
        {
            try { observer.OnVideoFrame(observerPts ?? ObserveTimestamp(pts)); }
            catch (Exception error) { Trace.TraceError("Playback video observer: {0}", error); }
        }
        lock (gate)
        {
            // A crop or stride conversion can replace the rented array with a smaller
            // one. Keep that independently owned picture instead of copying it again.
            transfer &= frame.Pixels.Length == pictureBytes;
            if (transfer) owned.Add(frame);
            var evicted = video.IsFull ? video.First?.Value : null;
            if (video.Enqueue(pts, duration, frame))
            {
                if (!ReferenceEquals(evicted, shown)) Recycle(evicted);
                StartWhenReady();
            }
            else if (transfer) Recycle(frame);
        }
    }

    public void ObserveDecoderAudio(TimeSpan pts, ReadOnlySpan<short> samples, int sampleRate, int channels)
    {
        if (!samples.IsEmpty && CurrentObserver is { } observer)
        {
            try { observer.OnDecoderAudioBuffer(ObserveTimestamp(pts), samples, new PlaybackPcmFormat(sampleRate, channels)); }
            catch (Exception error) { Trace.TraceError("Decoder audio observer: {0}", error); }
        }
    }

    public void AddAudio(TimeSpan pts, short[] samples)
    {
        if (CurrentObserver is { } observer)
        {
            try { observer.OnAudioBuffer(ObserveTimestamp(pts), samples, new PlaybackPcmFormat(sampleRate, channels)); }
            catch (Exception error) { Trace.TraceError("Playback audio observer: {0}", error); }
        }
        lock (gate)
        {
            if (!audio.Enqueue(pts, SampleTime(samples.Length / channels), samples)) return;
            // Keep the original block limit for long packets. Only short
            // packets need additional entries to cover the same time span.
            while (audio.Count > AudioBlocks && audio.Duration > WindowsAudioWindow)
                audio.RemoveFirst();
            StartWhenReady();
        }
    }

    private TimeSpan ObserveTimestamp(TimeSpan pts) => MapObserverTimestamp?.Invoke(pts) ?? pts + ObserverTimestampOffset;

    public ScreenFrame? ReadVideo() => ReadVideo(null);

    internal object? ReadVideoIdentity()
    {
        lock (gate)
        {
            AdvanceVideo();
            return shown;
        }
    }

    internal ScreenFrame? ReadVideo(PlaybackVideoReader? reader)
    {
        lock (gate)
        {
            AdvanceVideo();
            if (shown == null) return null;
            if (reader != null) return reader.ReadCurrent(shown, owned.Contains(shown));
            owned.Remove(shown);
            return shown;
        }
    }

    private void AdvanceVideo()
    {
        if (buffering || origin is not { } start) return;

        long now = time.GetTimestamp();
        if (audioStart.HasValue && time.GetElapsedTime(lastAudioRequest, now) >= AudioIdle)
        {
            audioStart = null;
            StartClock(now);
        }
        if (!audioStart.HasValue)
            clock.UpdateFromClock(time.GetElapsedTime(clockStarted, now));

        TimeSpan target = start + clock.Position;
        // The mixer can read video just before the next PCM block. If a short,
        // full queue has already evicted the target, present its first retained
        // picture only once playback has reached it within the current block.
        // Never advance the PCM head to compensate for video eviction.
        if (shown is not null && audioStart.HasValue && video.IsFull && video.First is { } retained &&
            retained.Start > target && BufferedVideo(retained.Start) < BufferTime)
        {
            var gap = retained.Start - target;
            if (gap <= lastAudioDuration && gap <= time.GetElapsedTime(lastAudioRequest, now))
                Show(retained.Value);
        }
        while (video.First is { } frame && frame.Start <= target)
        {
            Show(frame.Value);
            video.RemoveFirst();
        }

        // Preview has no PCM sink, so release consumed audio while keeping a jitter window.
        if (!audioStart.HasValue)
            RemoveExpiredAudio(target);
        CheckUnderflow(target);
    }

    public ScreenAudioFrame? ReadAudio(long firstSample, int count, bool managedClock = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(firstSample);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        lock (gate)
        {
            if (buffering || origin is not { } start)
                return null;

            long now = time.GetTimestamp();
            if (audioStart is null || managedAudioClock != managedClock ||
                (managedClock ? firstSample < expectedSample : firstSample != expectedSample))
            {
                // Preserve time already elapsed on the fallback clock when PCM takes over.
                if (audioStart is null)
                    clock.UpdateFromClock(time.GetElapsedTime(clockStarted, now));
                if (managedClock)
                {
                    if (audioStart is not null)
                        clock.AdvanceTo(clock.Position + time.GetElapsedTime(lastAudioRequest, now));

                    // A managed loop can start after the bounded queues have dropped earlier media.
                    if (audio.First is { } firstAudio)
                        clock.AdvanceTo(firstAudio.Start - start);
                    if (video.First is { } firstVideo && shown is null)
                        clock.AdvanceTo(firstVideo.Start - start);
                }
                clock.ReplaceAudio(null);
                audioStart = firstSample;
            }
            managedAudioClock = managedClock;
            lastAudioRequest = now;
            lastAudioDuration = SampleTime(count);
            TimeSpan position = clock.UpdateFromAudio(SampleTime(firstSample - audioStart.Value));
            // Capture can fill the bounded video queue before the first consumer read.
            // Until a picture has actually been shown, do not pin its clock behind
            // frames that have already been discarded. Rebase the PCM head as well.
            if (shown is null && video.First is { } retainedVideo && retainedVideo.Start > start + position)
            {
                clock.AdvanceTo(retainedVideo.Start - start);
                clock.ReplaceAudio(null);
                audioStart = firstSample;
                position = clock.Position;
            }
            expectedSample = checked(firstSample + count);
            TimeSpan target = start + position;
            RemoveExpiredAudio(target);
            if (CheckUnderflow(target))
                return null;

            long from = SampleIndex(position);
            long to = checked(from + count);
            short[]? result = null;
            while (audio.First is { } block)
            {
                long blockStart = SampleIndex(block.Start - start);
                long blockEnd = blockStart + block.Value.Length / channels;
                if (blockStart >= to)
                    break;

                long copyStart = Math.Max(blockStart, from);
                long copyEnd = Math.Min(blockEnd, to);
                if (copyEnd > copyStart)
                {
                    result ??= new short[checked(count * channels)];
                    block.Value.AsSpan((int)(copyStart - blockStart) * channels, (int)(copyEnd - copyStart) * channels)
                        .CopyTo(result.AsSpan((int)(copyStart - from) * channels));
                }
                if (blockEnd > to)
                    break;
                audio.RemoveFirst();
            }
            return result is null ? null : new ScreenAudioFrame(result, channels);
        }
    }

    // Some decoders report a nominal 30 fps duration for every picture. Bound
    // the sum by the retained timestamp range, without counting gaps as media.
    private TimeSpan BufferedVideo(TimeSpan first)
    {
        var span = video.End - first;
        return video.Duration < span ? video.Duration : span;
    }

    private void StartWhenReady()
    {
        // At high frame rates the 24-frame queue can never hold 300 ms.
        // Only a full queue may start with less video. Audio still needs its normal reserve.
        if (!buffering || audio.Duration < BufferTime ||
            video.First is not { } firstVideo || audio.First is not { } firstAudio)
            return;

        var bufferedVideo = BufferedVideo(firstVideo.Start);
        var shortQueue = bufferedVideo < BufferTime;
        if (shortQueue && !video.IsFull) return;

        var earliest = firstVideo.Start <= firstAudio.Start ? firstVideo.Start : firstAudio.Start;
        // Clear also discards the displayed frame, so first start and reset align identically.
        if (shown is null || shortQueue)
        {
            var overlapStart = firstVideo.Start >= firstAudio.Start ? firstVideo.Start : firstAudio.Start;
            var overlapEnd = video.End <= audio.End ? video.End : audio.End;
            var available = overlapEnd - overlapStart;
            var required = shortQueue ? TimeSpan.FromTicks(Math.Min(ShortQueueOverlap.Ticks, bufferedVideo.Ticks)) : BufferTime;
            if (available < required) return;

            // Preserve the required overlap for the wait until the next mixer tick
            // and its first PCM block. Only use surplus time to stay ahead of video eviction.
            var lead = shortQueue ? TimeSpan.FromTicks(Math.Min(ShortQueueOverlap.Ticks, (available - required).Ticks)) : TimeSpan.Zero;
            earliest = overlapStart + lead;
        }
        origin ??= earliest;
        clock.AdvanceTo(earliest - origin.Value);
        clock.ReplaceAudio(null);
        audioStart = null;
        StartClock(time.GetTimestamp());
        buffering = false;
    }

    private bool CheckUnderflow(TimeSpan target)
    {
        if (target < video.End || target < audio.End)
            return false;
        buffering = true;
        audioStart = null;
        return true;
    }

    private void StartClock(long now)
    {
        clockStarted = now;
        clock.UseClock();
    }

    private void RemoveExpiredAudio(TimeSpan target)
    {
        while (audio.First is { } block && block.End <= target)
            audio.RemoveFirst();
    }

    private TimeSpan SampleTime(long samples) => TimeSpan.FromTicks((long)((Int128)samples * TimeSpan.TicksPerSecond / sampleRate));

    private long SampleIndex(TimeSpan position) =>
        (long)Math.Round(position.Ticks * (double)sampleRate / TimeSpan.TicksPerSecond);

    public void Clear()
    {
        lock (gate)
        {
            origin = null;
            buffering = true;
            audioStart = null;
            shown = null;
            owned.Clear();
            spare.Clear();
            pictureBytes = 0;
            clock.Reset();
            video.Clear();
            audio.Clear();
        }
    }
}
