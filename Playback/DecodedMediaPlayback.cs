using System.Diagnostics;
using System.Runtime.InteropServices;
using HaishinKit.Codecs;
using HaishinKit.Mixer.Screens;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Mixer.Video;
using HaishinKit.Streaming;

namespace HaishinKit.Playback;

/// <summary>Schedules decoded video and PCM on a shared presentation timeline.</summary>
internal sealed class DecodedMediaPlayback(int sampleRate, int channels, TimeProvider time) : IDecodedAudioSink
{
    internal static readonly TimeSpan BufferTime = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan ShortQueueOverlap = TimeSpan.FromMilliseconds(40);
    // RTMP timestamps can round to whole milliseconds even for 2.5 ms Opus packets.
    private static readonly TimeSpan AudioTimestampTolerance = TimeSpan.FromMilliseconds(1.1);
    private static readonly TimeSpan AudioIdle = TimeSpan.FromMilliseconds(150);
    private readonly object gate = new();
    private const int VideoCapacity = 24;
    private readonly PlaybackBuffer<ScreenFrame> video = new(VideoCapacity);
    // Video decoder reordering can put PCM several seconds ahead at low frame rates.
    // 3.84 s holds 1,536 short Opus packets (2.5 ms). Cap even shorter trimmed blocks.
    private const int BaseAudioBlocks = 128;
    private const int AudioCapacity = 1536;
    private static readonly TimeSpan AudioWindow = TimeSpan.FromMilliseconds(3840);
    private readonly PlaybackBuffer<short[]> audio = new(AudioCapacity);
    private Queue<(TimeSpan Start, short[] Samples)>? retainedAudio;
    private (TimeSpan Start, TimeSpan End)? outgoingAudio;
    private int retainedSamples;
    private readonly MediaPlaybackClock clock = new();
    private TimeSpan? origin;
    private TimeSpan videoPresentationOffset;
    private long clockStarted;
    private bool buffering = true;
    internal bool AllowVideoOnly { get; init; }
    private long? firstVideoAt;
    private bool receivedAudio;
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

    // HostOutput can transfer P010 pictures only if it also preserves the HLG check.
    internal static (DecodedMediaPlayback? Receiver, bool Hlg) HostReceiver(VideoDecoderOutput? output) =>
        output?.Target is DecodedMediaPlayback sink && output == sink.QueueHlgVideo
            ? (sink, true) : (Receiver(output), false);

    internal void QueueVideo(ScreenFrame frame, TimeSpan pts, TimeSpan duration) => AddVideo(pts, duration, frame);

    internal void QueueHlgVideo(ScreenFrame frame, TimeSpan pts, TimeSpan duration) =>
        EnqueueHlgVideo(frame, pts, duration, transfer: false);

    internal void EnqueueHlgVideo(ScreenFrame frame, TimeSpan pts, TimeSpan duration, bool transfer)
    {
        if (VideoCancellation.IsCancellationRequested) return;
        // Only inspect metadata. Accessing Pixels.Span would force a GPU readback.
        long pixels = (long)frame.Width * frame.Height;
        if (frame.Format != VideoLayerFormat.P010HlgBt2020 ||
            frame.Width <= 0 || frame.Height <= 0 || ((frame.Width | frame.Height) & 1) != 0 ||
            pixels > int.MaxValue / 3 || frame.Pixels.Length != pixels * 3)
            throw new InvalidDataException("The selected HLG decoder must output packed BT.2020 HLG P010.");
        EnqueueVideo(pts, duration, frame, null, transfer);
    }

    // A synchronous decoder may still emit while a cancelled Push or Drain finishes.
    // Keep the direct QueueVideo callback so built-in decoders can still recycle owned frames.
    // Keep the setter for SRT providers that scope the token themselves.
    internal CancellationToken VideoCancellation { get; set; }

    internal void PushVideo(IVideoDecoder decoder, ReadOnlySpan<byte> data,
        TimeSpan pts, TimeSpan? dts, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        VideoCancellation = cancellation;
        try { decoder.Push(data, pts, dts); }
        finally { VideoCancellation = default; }
        cancellation.ThrowIfCancellationRequested();
    }

    internal void DrainVideo(IVideoDecoder? decoder, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (decoder is null) return;
        VideoCancellation = cancellation;
        try { decoder.Drain(cancellation); }
        finally { VideoCancellation = default; }
        cancellation.ThrowIfCancellationRequested();
    }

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
        if (frame == null || !owned.Remove(frame) || GpuPlaybackDecoderFactory.ReleasePicture(frame)) return;
        if (spare.Count >= VideoCapacity ||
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

    public bool HasDecodedMedia => GetReadiness().HasMedia;

    internal (bool HasMedia, bool IsBuffering) GetReadiness()
    {
        lock (gate)
        {
            if (buffering && firstVideoAt.HasValue && !receivedAudio) StartWhenReady();
            return (origin.HasValue || (video.First.HasValue && audio.First.HasValue), buffering);
        }
    }

    public bool IsBuffering => GetReadiness().IsBuffering;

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
        if (VideoCancellation.IsCancellationRequested) return;
        if (CurrentObserver is { } observer)
        {
            try { observer.OnVideoFrame(observerPts ?? ObserveTimestamp(pts)); }
            catch (Exception error) { Trace.TraceError("Playback video observer: {0}", error); }
        }
        lock (gate)
        {
            // An observer can stop playback from inside OnVideoFrame.
            if (VideoCancellation.IsCancellationRequested) return;
            // Apply RTCP alignment to both borrowed and owned pictures after observing decoder PTS.
            pts += videoPresentationOffset;
            // A crop or stride conversion can replace the rented array with a smaller
            // one. Keep that independently owned picture instead of copying it again.
            transfer = transfer && (frame.Pixels.Length == pictureBytes || GpuPlaybackDecoderFactory.IsGpuPicture(frame));
            if (transfer) owned.Add(frame);
            var evicted = video.IsFull ? video.First?.Value : null;
            if (video.Enqueue(pts, duration, frame))
            {
                if (!ReferenceEquals(evicted, shown)) Recycle(evicted);
                if (AllowVideoOnly) firstVideoAt ??= time.GetTimestamp();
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
            var duration = SampleTime(samples.Length / channels);
            // A new timeline can deliver PCM before video confirms the restart.
            // Keep arrival order until we know the new origin. A late old packet
            // must not block earlier PTS from entering this temporary queue.
            if (retainedAudio is { } pending && duration > TimeSpan.Zero && duration <= AudioWindow)
            {
                pending.Enqueue((pts, samples));
                retainedSamples += samples.Length;
                while (pending.Count > AudioCapacity || SampleTime(retainedSamples / channels) > AudioWindow)
                    retainedSamples -= pending.Dequeue().Samples.Length;
            }
            if (!audio.Enqueue(pts, duration, samples)) return;
            receivedAudio = true;
            // Keep the original block limit for long packets. Only short
            // packets need additional entries to cover the same time span.
            while (audio.Count > BaseAudioBlocks && audio.Duration > AudioWindow)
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
        // A burst may already have filled the queue before the audio grace period elapsed.
        if (buffering && firstVideoAt.HasValue && !receivedAudio) StartWhenReady();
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
        // A burst can evict the initial presentation time before the first
        // pull. With no PCM clock, rejoin the retained video window.
        if (AllowVideoOnly && !receivedAudio && video.IsFull &&
            video.First is { } head && head.Start > target)
        {
            target = video.End - head.Start > BufferTime ? video.End - BufferTime : head.Start;
            clock.AdvanceTo(target - start);
            StartClock(now);
        }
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
        // A public pull can use either clock and always owns its samples.
        var reader = managedClock ? PlaybackAudioReader.TakePending() : null;
        ArgumentOutOfRangeException.ThrowIfNegative(firstSample);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        lock (gate)
        {
            if (buffering || !receivedAudio || origin is not { } start)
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
                    result ??= reader?.Prepare(checked(count * channels)) ?? new short[checked(count * channels)];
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

    // Called only while buffering, under gate. Count PCM within the retained video
    // interval once, even when decoded blocks overlap. Do not consume either queue.
    private TimeSpan? FindAudioStart(TimeSpan start, TimeSpan end, TimeSpan required, bool shortQueue)
    {
        var maxLead = shortQueue ? ShortQueueOverlap : TimeSpan.Zero;
        var firstPull = shortQueue ? required : ShortQueueOverlap;
        var through = start;
        var covered = TimeSpan.Zero;
        foreach (var block in audio)
        {
            if (block.Start >= end) break;
            if (block.End <= through) continue;
            if (block.Start > through && (covered == TimeSpan.Zero || block.Start - through > AudioTimestampTolerance))
            {
                // Protect the first mixer tick and its PCM block. After that, isolated
                // losses reduce the reserve without requiring a lossless 300 ms run.
                if (covered < firstPull)
                {
                    start = block.Start;
                    covered = TimeSpan.Zero;
                }
                else if (shortQueue) break;
                through = block.Start;
            }
            var until = block.End < end ? block.End : end;
            covered += until - through;
            through = until;
            if (covered >= required + maxLead) return start + maxLead;
        }
        // A full short queue can only advance by the surplus before the first gap.
        return covered >= required ? start + (covered - required) : null;
    }

    private void StartWhenReady()
    {
        // At high frame rates the 24-frame queue can never hold 300 ms.
        // Only a full queue may start with less video. Audio still needs its normal reserve.
        if (!buffering || video.First is not { } firstVideo) return;

        var bufferedVideo = BufferedVideo(firstVideo.Start);
        var shortQueue = bufferedVideo < BufferTime;
        if (shortQueue && !video.IsFull) return;

        // RTMP does not require an audio track. Wait one jitter window for late
        // PCM before using the monotonic clock. Once PCM arrives, keep the
        // normal A/V overlap and rebuffering rules for this publisher.
        if (!receivedAudio && firstVideoAt is long since)
        {
            var now = time.GetTimestamp();
            if (time.GetElapsedTime(since, now) < BufferTime) return;
            var start = video.End - firstVideo.Start > BufferTime ? video.End - BufferTime : firstVideo.Start;
            origin ??= start;
            clock.AdvanceTo(start - origin.Value);
            StartClock(now);
            buffering = false;
            return;
        }

        if (audio.Duration < BufferTime || audio.First is not { } firstAudio) return;
        var earliest = firstVideo.Start <= firstAudio.Start ? firstVideo.Start : firstAudio.Start;
        // Clear also discards the displayed frame, so first start and reset align identically.
        if (shown is null || shortQueue)
        {
            var overlapStart = firstVideo.Start >= firstAudio.Start ? firstVideo.Start : firstAudio.Start;
            var overlapEnd = video.End <= audio.End ? video.End : audio.End;
            var required = shortQueue ? TimeSpan.FromTicks(Math.Min(ShortQueueOverlap.Ticks, bufferedVideo.Ticks)) : BufferTime;
            if (overlapEnd - overlapStart < required ||
                FindAudioStart(overlapStart, overlapEnd, required, shortQueue) is not { } position) return;
            earliest = position;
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

    internal void BeginAudioRetention()
    {
        lock (gate)
        {
            if (retainedAudio != null) return;
            outgoingAudio = audio.LastStart is { } last ? (last, audio.End) : null;
            retainedAudio = new();
        }
    }

    internal void DiscardRetainedAudio()
    {
        lock (gate)
        {
            retainedAudio = null;
            retainedSamples = 0;
        }
    }

    public void Clear() => ResetTimeline(null);

    internal void ResynchronizeVideo(TimeSpan offset) => ResetTimeline(null, TimeSpan.Zero, offset);

    // Keep the entry point used by earlier RTMP packages.
    internal void ResetTimeline(TimeSpan? newOrigin) => ResetTimeline(newOrigin, TimeSpan.Zero);

    // The new origin is expressed on the previous playout timeline. Restore PCM
    // under the same lock as the reset, without invoking decoder observers twice.
    internal void ResetTimeline(TimeSpan? newOrigin, TimeSpan firstPicturePts) =>
        ResetTimeline(newOrigin, firstPicturePts, TimeSpan.Zero);

    private void ResetTimeline(TimeSpan? newOrigin, TimeSpan firstPicturePts, TimeSpan videoOffset)
    {
        lock (gate)
        {
            origin = null;
            videoPresentationOffset = videoOffset;
            firstVideoAt = null;
            receivedAudio = false;
            buffering = true;
            audioStart = null;
            shown = null;
            foreach (var frame in owned) GpuPlaybackDecoderFactory.ReleasePicture(frame);
            owned.Clear();
            spare.Clear();
            pictureBytes = 0;
            clock.Reset();
            video.Clear();
            audio.Clear();
            var pending = retainedAudio;
            retainedAudio = null;
            retainedSamples = 0;
            if (newOrigin is not { } start || pending is null) return;
            // Walk back from the newest PCM so an interleaved packet on the
            // outgoing clock cannot set the monotonic queue's high-water mark.
            var blocks = pending.ToArray();
            var limit = start + AudioWindow;
            int first = blocks.Length;
            for (int i = blocks.Length - 1; i >= 0; i--)
            {
                var block = blocks[i];
                if (block.Start >= limit) continue;
                var duration = SampleTime(block.Samples.Length / channels);
                if (block.Start + duration <= start - AudioWindow) continue;
                blocks[--first] = block;
                limit = block.Start;
            }
            // A late outgoing packet at the very end has no following packet
            // for the reverse pass to compare with. Across a short gap, only
            // reject a block that continues exactly where the old audio ended.
            // The interval between decode and presentation is not an audio gap.
            var through = firstPicturePts > TimeSpan.Zero ? start + firstPicturePts : start;
            foreach (var block in blocks.AsSpan(first))
            {
                if (outgoingAudio is { } old && through < old.Start && block.Start >= old.Start &&
                    block.Start - through > AudioTimestampTolerance &&
                    (block.Start - through > BufferTime || (block.Start - old.End).Duration() <= AudioTimestampTolerance))
                    break;
                var duration = SampleTime(block.Samples.Length / channels);
                audio.Enqueue(block.Start - start, duration, block.Samples);
                if (block.Start + duration > through) through = block.Start + duration;
            }
            receivedAudio = audio.Count != 0;
        }
    }
}
