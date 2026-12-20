using System.Numerics;
using System.Runtime.InteropServices;

namespace HaishinKit.Streaming;

/// <summary>Interleaves coded-order video and audio, inferring video DTS when necessary.</summary>
/// <remarks>Serialize both tracks on the same timeline. Consume the borrowed batch, including
/// any awaited writes, before the next Append, Complete or Discard reuses the storage.</remarks>
internal sealed class EncodedMediaTimingBuffer(int maxBFrames, int frameRate, bool allowAudioPreroll = false, bool acceptDecodeTime = false)
{
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(2);

    // One encoder batch, DTS lookahead and presentation delay can overlap.
    // Keep the normal two-second bound for short runs and cap slow streams at
    // four seconds. The byte and sample limits always apply.
    private const double MaxWindowSeconds = 4;
    private static double RequiredSeconds(int bFrames, int fps) => 3d * (bFrames + 1) / fps + 0.25;

    internal static void ValidateMixerTiming(VideoStreamFormat video)
    {
        if (video.MaxBFrames > 0 && RequiredSeconds(video.MaxBFrames, video.FrameRate) > MaxWindowSeconds)
            throw new NotSupportedException("The frame rate is too low for the requested B-frame reorder window. Reduce MaxBFrames or increase FrameRate.");
    }

    internal TimeSpan QueueWindow { get; } = frameRate > 0
        ? TimeSpan.FromSeconds(Math.Clamp(RequiredSeconds(maxBFrames, frameRate), 2, MaxWindowSeconds))
        : Window;
    internal const int ByteCapacity = 8 * 1024 * 1024;
    private readonly List<TimedSample> output = new();
    // Reuse size classes independently so a burst of IDRs cannot turn every queued
    // sample into a maximum-sized allocation. Idle storage is bounded per session.
    private readonly Stack<byte[]>?[] free = new Stack<byte[]>?[BitOperations.Log2((uint)ByteCapacity) + 1];
    private int cachedBytes;
    private long? started;
    private readonly Queue<StreamSample> video = new();
    private readonly Queue<StreamSample> audio = new();
    private readonly Queue<StreamSample> ready = new();
    private readonly PriorityQueue<TimeSpan, TimeSpan> slots = new();
    private TimeSpan? origin;
    private TimeSpan delay;
    private TimeSpan? lastDecode;
    private TimeSpan? lastAudio;
    private TimeSpan? lastOutput;
    private int bytes;
    private bool closed;
    private bool? explicitDecodeTime;

    internal readonly record struct TimedSample(bool Video, StreamSample Sample);
    public bool IsInitialized => origin.HasValue;
    public int PendingBytes => bytes;

    private ReadOnlyMemory<byte> Copy(ReadOnlySpan<byte> data, ReadOnlySpan<byte> prefix)
    {
        int length = data.Length + prefix.Length;
        if (length == 0) return ReadOnlyMemory<byte>.Empty;
        uint capacity = BitOperations.RoundUpToPowerOf2((uint)length);
        var pool = free[BitOperations.Log2(capacity)];
        byte[] buffer;
        if (pool != null && pool.TryPop(out var available))
        {
            buffer = available;
            cachedBytes -= buffer.Length;
        }
        else buffer = GC.AllocateUninitializedArray<byte>((int)capacity);
        prefix.CopyTo(buffer);
        data.CopyTo(buffer.AsSpan(prefix.Length));
        return buffer.AsMemory(0, length);
    }

    private void RecycleOutput()
    {
        foreach (var item in output)
        {
            // Only Copy-created slices ever enter these queues, never the caller's input.
            if (item.Sample.Data.IsEmpty || !MemoryMarshal.TryGetArray(item.Sample.Data, out var segment))
                continue;
            var buffer = segment.Array!;
            if (buffer.Length > ByteCapacity - cachedBytes) continue;
            (free[BitOperations.Log2((uint)buffer.Length)] ??= new()).Push(buffer);
            cachedBytes += buffer.Length;
        }
        output.Clear();
    }

    public List<TimedSample> Append(StreamSample sample, bool isVideo, ReadOnlySpan<byte> prefix = default)
    {
        RecycleOutput();
        TimeSpan earliest = allowAudioPreroll && !isVideo ? -Window : TimeSpan.Zero;
        if (closed || sample.PresentationTime < earliest ||
            (sample.DecodeTime.HasValue && (!acceptDecodeTime ||
                (!isVideo && sample.DecodeTime != sample.PresentationTime))))
            throw new InvalidDataException("Invalid encoded media timestamps.");
        if (sample.Data.Length > ByteCapacity - bytes - prefix.Length || video.Count + audio.Count + ready.Count >= 1024)
            throw new InvalidDataException("Encoded media exceeded the timing buffer capacity.");
        started ??= System.Diagnostics.Stopwatch.GetTimestamp();
        if (origin is null && System.Diagnostics.Stopwatch.GetElapsedTime(started.Value) >= QueueWindow)
            throw new InvalidDataException("Encoded media timing did not initialize within the reorder window.");

        if (isVideo)
        {
            explicitDecodeTime ??= sample.DecodeTime.HasValue;
            if (explicitDecodeTime != sample.DecodeTime.HasValue)
                throw new InvalidDataException("Video must consistently supply decode timestamps or presentation timestamps only.");
            if (explicitDecodeTime == false)
                slots.Enqueue(sample.PresentationTime, sample.PresentationTime);
            video.Enqueue(sample with { Data = Copy(sample.Data.Span, prefix) });
        }
        else
        {
            if (sample.PresentationTime <= lastAudio)
                throw new InvalidDataException("Audio presentation timestamps must increase.");
            lastAudio = sample.PresentationTime;
            audio.Enqueue(sample with { Data = Copy(sample.Data.Span, prefix) });
        }
        bytes += sample.Data.Length + prefix.Length;

        if (acceptDecodeTime)
            CheckPendingSpan();
        if (origin is null && audio.TryPeek(out var firstAudio))
        {
            if (explicitDecodeTime == true && video.TryPeek(out var firstVideo))
                origin = Min(firstAudio.PresentationTime, Min(firstVideo.PresentationTime, firstVideo.DecodeTime!.Value));
            else if (video.Count >= maxBFrames + 2)
                Initialize(firstAudio.PresentationTime, maxBFrames);
        }
        Drain(flush: false);
        if (!acceptDecodeTime)
            CheckPendingSpan();
        return output;
    }

    public void Discard()
    {
        closed = true;
        video.Clear();
        audio.Clear();
        ready.Clear();
        slots.Clear();
        output.Clear();
        Array.Clear(free);
        cachedBytes = 0;
        bytes = 0;
    }

    public List<TimedSample> Complete()
    {
        output.Clear();
        closed = true;
        if (origin is null && video.Count != 0 && audio.TryPeek(out var firstAudio))
            Initialize(firstAudio.PresentationTime, video.Count > maxBFrames + 1 ? maxBFrames : 0);
        Drain(flush: true);
        return output;
    }

    private void Initialize(TimeSpan firstAudio, int unresolved)
    {
        // The 1,024-sample limit bounds the startup scratch space to 8 KiB.
        Span<TimeSpan> sorted = stackalloc TimeSpan[video.Count];
        int index = 0;
        foreach (var sample in video) sorted[index++] = sample.PresentationTime;
        sorted.Sort();
        TimeSpan gap = TimeSpan.Zero;
        for (int i = 1; i < sorted.Length - unresolved; i++)
        {
            TimeSpan next = sorted[i] - sorted[i - 1];
            if (next < TimeSpan.FromMilliseconds(1) || next > Window)
                throw new InvalidDataException("Encoded video has an unsupported timestamp cadence.");
            if (next > gap)
                gap = next;
        }
        if (gap == TimeSpan.Zero && sorted.Length > 1)
            throw new InvalidDataException("Could not infer the encoded video cadence.");
        long units = (gap.Ticks * maxBFrames + TimeSpan.TicksPerMillisecond - 1) / TimeSpan.TicksPerMillisecond;
        delay = TimeSpan.FromMilliseconds(units);
        origin = sorted[0] < firstAudio ? sorted[0] : firstAudio;
    }

    private void Drain(bool flush)
    {
        if (origin is not { } start)
            return;
        while (video.Count > (flush || explicitDecodeTime == true ? 0 : maxBFrames))
        {
            StreamSample sample = video.Dequeue();
            TimeSpan pts = sample.PresentationTime - start + delay;
            TimeSpan dts = sample.DecodeTime is { } explicitTime
                ? explicitTime - start : Min(slots.Dequeue() - start, pts);
            if (pts < TimeSpan.Zero || dts < TimeSpan.Zero)
                throw new InvalidDataException("Encoded media precedes the common time origin.");
            if (dts <= lastDecode)
                throw new InvalidDataException("Video decode order exceeds the configured reordering window.");
            lastDecode = dts;
            ready.Enqueue(sample with { PresentationTime = pts, DecodeTime = dts });
        }
        if (lastDecode is null || lastAudio is null)
            return;
        TimeSpan audioLimit = lastAudio.Value - start + delay;
        TimeSpan limit = flush ? TimeSpan.MaxValue : lastDecode.Value < audioLimit ? lastDecode.Value : audioLimit;
        while (ready.Count != 0 || audio.Count != 0)
        {
            bool hasAudio = audio.TryPeek(out var nextAudio);
            bool hasVideo = ready.TryPeek(out var nextVideo);
            TimeSpan audioTime = hasAudio ? nextAudio.PresentationTime - start + delay : TimeSpan.MaxValue;
            bool sendAudio = hasAudio && (!hasVideo || audioTime <= nextVideo.DecodeTime!.Value);
            TimeSpan time = sendAudio ? audioTime : nextVideo.DecodeTime!.Value;
            if (time > limit)
                break;
            if (time < lastOutput)
                throw new InvalidDataException("Encoded media arrived behind the interleaving clock.");
            StreamSample sample = sendAudio
                ? audio.Dequeue() with { PresentationTime = time, DecodeTime = time }
                : ready.Dequeue();
            lastOutput = time;
            bytes -= sample.Data.Length;
            output.Add(new(!sendAudio, sample));
        }
    }

    private static TimeSpan Min(TimeSpan left, TimeSpan right) => left < right ? left : right;

    private void CheckPendingSpan()
    {
        TimeSpan earliest = TimeSpan.MaxValue, latest = TimeSpan.MinValue;
        void Include(TimeSpan time)
        {
            if (time < earliest) earliest = time;
            if (time > latest) latest = time;
        }
        foreach (var sample in video) Include(sample.PresentationTime);
        foreach (var sample in audio) Include(sample.PresentationTime);
        foreach (var sample in ready) Include(sample.PresentationTime + origin!.Value - delay);
        if (latest >= earliest && latest - earliest > QueueWindow)
            throw new InvalidDataException("Encoded media exceeded the reorder window for queued timestamps.");
    }
}
