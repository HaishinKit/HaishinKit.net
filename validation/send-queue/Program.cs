using HaishinKit.Mixer.Graphics;
using HaishinKit.Mixer;
using HaishinKit.Mixer.Audio;
using HaishinKit.Mixer.Video;

// No device, codec or network dependency. Only the producer and sender are measured.
var format = new MixerAudioFormat(48000, 2);
var transport = new TaskCompletionSource().Task;
foreach (bool hlg in new[] { false, true })
{
    using var queue = new MediaSendQueue(160, 96);
    using var timeout = new CancellationTokenSource();
    var sink = new Sink(hlg);
    var frame = new byte[160 * 96 * 3 / 2];
    var block = new short[4096];
    var scene = new VideoLayer[20];
    var pixels = new byte[6];
    using var failure = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    Exception? error = null;
    void Produce(int i)
    {
        var time = TimeSpan.FromTicks(i);
        if (hlg)
        {
            int count = Sink.Layers(i);
            if (count > 0) scene[count - 1] = new(pixels, 2, 2, i, 0, 2, 2);
            queue.VideoHlg(time, scene.AsSpan(0, count));
            if (count > 0) scene[count - 1] = default;
        }
        else
        {
            frame[0] = frame[^1] = (byte)i;
            queue.Video(time, frame);
            frame[0] = frame[^1] = 0;
        }
        int length = Sink.Samples(i);
        if (length > 0) block[0] = block[length - 1] = (short)i;
        queue.Audio(time, block.AsSpan(0, length));
        if (length > 0) block[0] = block[length - 1] = 0;
    }

    // Grow several buffers to the largest block before starting the worker.
    for (int i = 0; i < 8; i++) Produce(i);
    var sender = new Thread(() =>
    {
        try
        {
            queue.Send(sink, transport, format, timeout, TimeSpan.FromSeconds(5), static _ => { },
                transform: hlg ? sink.Transform : null);
        }
        catch (Exception ex) { error = ex; }
        finally { failure.Cancel(); }
    }) { IsBackground = true };
    sender.Start();
    void AwaitBlock(int i)
    {
        while (Volatile.Read(ref sink.Received) < i)
        {
            if (failure.IsCancellationRequested) throw error ?? new TimeoutException();
            Thread.Yield();
        }
    }
    long start = 0;
    try
    {
        for (int i = 8; i < Sink.End; i++)
        {
            AwaitBlock(i);
            if (i == Sink.Warmup) start = GC.GetAllocatedBytesForCurrentThread();
            // Regularly let the worker park on an empty queue, like a paced live input.
            if (i % 32 == 0) Thread.Sleep(1);
            Produce(i);
        }
        AwaitBlock(Sink.End);
    }
    finally { queue.Drain(); }
    long produced = GC.GetAllocatedBytesForCurrentThread() - start;
    if (!sender.Join(5000)) throw new TimeoutException("Sender did not drain.");
    if (error != null) throw error;
    Console.WriteLine($"{(hlg ? "HLG" : "SDR")} + PCM, {Sink.End - Sink.Warmup} pairs: " +
        $"producer {produced} bytes, sender {sink.Allocated} bytes");
    if (produced != 0 || sink.Allocated != 0)
        throw new IOException("Steady-state queue allocated after warm-up.");
}

// Drain only from the last callback. A queue already draining at Send entry skips warm-up.
using (var queue = new MediaSendQueue(1920, 1080))
using (var timeout = new CancellationTokenSource())
using (var gpu = new NativeFrame(1920, 1080))
{
    var sink = new NativeSink(queue);
    for (int i = 0; i < 6; i++) queue.VideoGpu(TimeSpan.FromTicks(i), gpu);
    long before = GC.GetAllocatedBytesForCurrentThread();
    queue.Send(sink, transport, format, timeout, TimeSpan.FromSeconds(5), static _ => { });
    long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
    if (sink.Count != 6 || bytes >= gpu.ByteCount)
        throw new IOException($"Native sender processed {sink.Count} frames and allocated {bytes} bytes.");
    Console.WriteLine($"PASS: 6 native frames, sender {bytes} bytes");
}

// Switch from native to packed video, then pause inside the first audio callback. The prewarmed buffers must absorb
// 15 frames and 26 PCM blocks including the one currently owned by the sink.
using (var queue = new MediaSendQueue(160, 96))
using (var timeout = new CancellationTokenSource())
using (var entered = new ManualResetEventSlim())
using (var resume = new ManualResetEventSlim())
{
    var sink = new BlockedSink(entered, resume);
    var frame = new byte[160 * 96 * 3 / 2];
    var block = new short[1920];
    using var gpu = new NativeFrame(160, 96);
    queue.VideoGpu(default, gpu);
    queue.Video(default, frame);
    queue.Audio(default, block);
    var worker = Task.Run(() => queue.Send(sink, transport, format, timeout, TimeSpan.FromSeconds(10), static _ => { }));
    try
    {
        if (!entered.Wait(5000)) throw new TimeoutException("Worker did not consume the first block.");
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 15; i++) queue.Video(TimeSpan.FromTicks(i), frame);
        for (int i = 1; i < 26; i++) queue.Audio(TimeSpan.FromTicks(i), block);
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        if (bytes != 0) throw new IOException($"Short sender stall allocated {bytes} bytes.");
    }
    finally
    {
        queue.Drain();
        resume.Set();
        await worker.WaitAsync(TimeSpan.FromSeconds(10));
    }
    if (sink.Native != 1 || sink.Video != 16 || sink.Audio != 26) throw new IOException("Lost queued media after stall.");
    Console.WriteLine("PASS: short sender stall, 15 SDR frames and 26 PCM blocks, 0 B");
}

using (var queue = new MediaSendQueue(2, 2))
using (var timeout = new CancellationTokenSource())
{
    try
    {
        queue.Send(new Sink(false), transport, format, timeout, TimeSpan.FromMilliseconds(100), static _ => { });
        throw new IOException("An idle sender ignored its deadline.");
    }
    catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
}
Console.WriteLine("PASS: idle sender wakes on cancellation");

sealed class Sink(bool hlg) : IFormattedMediaMixerOutput
{
    public const int Warmup = 512, End = Warmup + 4096;
    public int Received;
    public long Allocated;
    long baseline;
    bool video;
    readonly byte[] transformed = new byte[160 * 96 * 3];

    public static int Layers(int i) => i < 8 ? 20 : i % 21;
    public static int Samples(int i) => i < 8 ? 4096 : (i % 4) switch { 0 => 0, 1 => 2, 2 => 1920, _ => 4096 };

    public ReadOnlyMemory<byte> Transform(ReadOnlySpan<VideoLayer> layers)
    {
        if (layers.Length != Layers(Received) || (!layers.IsEmpty && layers[^1].X != Received))
            throw new IOException("HLG layer count or ownership changed.");
        transformed[0] = transformed[^1] = (byte)Received;
        return transformed;
    }

    public void OnVideo(TimeSpan time, ReadOnlySpan<byte> bytes, int width, int height)
    {
        if (video || time.Ticks != Received || width != 160 || height != 96 ||
            bytes.Length != width * height * 3 / (hlg ? 1 : 2) ||
            bytes[0] != (byte)Received || bytes[^1] != (byte)Received)
            throw new IOException("Wrong frame length, order or contents.");
        video = true;
    }

    public void OnAudio(TimeSpan time, ReadOnlySpan<short> samples, MixerAudioFormat format)
    {
        if (!video || time.Ticks != Received || samples.Length != Samples(Received) ||
            (!samples.IsEmpty && (samples[0] != Received || samples[^1] != Received)))
            throw new IOException("Wrong PCM length, order or contents.");
        video = false;
        int next = Received + 1;
        if (next == Warmup) baseline = GC.GetAllocatedBytesForCurrentThread();
        if (next == End) Allocated = GC.GetAllocatedBytesForCurrentThread() - baseline;
        Volatile.Write(ref Received, next);
    }
}

sealed class BlockedSink(ManualResetEventSlim entered, ManualResetEventSlim resume) : IFormattedMediaMixerOutput, IGpuVideoOutput
{
    public int Native, Video, Audio;
    public GpuVideoSubmission SubmitGpuVideo(TimeSpan time, GpuVideoFrame frame)
    {
        Native++;
        return GpuVideoSubmission.Accepted;
    }
    public void OnVideo(TimeSpan time, ReadOnlySpan<byte> bytes, int width, int height) => Video++;
    public void OnAudio(TimeSpan time, ReadOnlySpan<short> samples, MixerAudioFormat format)
    {
        if (++Audio != 1) return;
        entered.Set();
        if (!resume.Wait(7000)) throw new TimeoutException("Sender was never resumed.");
    }
}

sealed class NativeFrame(int width, int height)
    : GpuVideoFrame(width, height, VideoLayerFormat.Nv12Bt601, VideoSurfaceStorage.IOSurface)
{
    public override GpuVideoFrame Retain() => new NativeFrame(Width, Height);
    public override bool TryCopyTo(Span<byte> pixels) => throw new InvalidOperationException();
    public override void Dispose() { }
}

sealed class NativeSink(MediaSendQueue queue) : IFormattedMediaMixerOutput, IGpuVideoOutput
{
    public int Count;
    public GpuVideoSubmission SubmitGpuVideo(TimeSpan time, GpuVideoFrame frame)
    {
        if (++Count == 6) queue.Drain();
        return GpuVideoSubmission.Accepted;
    }
    public void OnVideo(TimeSpan time, ReadOnlySpan<byte> bytes, int width, int height) => throw new InvalidOperationException();
    public void OnAudio(TimeSpan time, ReadOnlySpan<short> samples, MixerAudioFormat format) => throw new InvalidOperationException();
}
