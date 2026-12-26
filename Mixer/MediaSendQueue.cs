using HaishinKit.Mixer.Audio;
using HaishinKit.Mixer.Video;
using HaishinKit.Mixer.Graphics;

namespace HaishinKit.Mixer;

// Bound latency to about half a second at 30 video and 50 audio blocks per second.
// A blocked connection must not stall capture or accumulate unbounded media.
/// <summary>Bounds queued media and transfers it on a caller-owned encoder/transport worker.</summary>
/// <remarks>Video and PCM inputs are copied. Scene-layer arrays are copied but their pixel memories must remain immutable.</remarks>
public sealed class MediaSendQueue : IDisposable
{
    enum State { Sending, Stopped, Overflow, Draining }
    volatile State state;
    volatile GpuVideoDiagnostic? lastGpuReadback;
    internal bool ReportAudioTime { get; init; }
    internal bool AllowCleanTransportStop { get; init; }
    readonly record struct Packet(TimeSpan Time, int Length, byte[]? Video = null, short[]? Audio = null, VideoLayer[]? Hlg = null, GpuVideoFrame? Gpu = null, byte TrackId = 0, int TrackWidth = 0, int TrackHeight = 0);
    readonly object gate = new();
    readonly Queue<Packet> packets;
    // Half a second at 30 fps / 20 ms PCM, plus the packet being sent.
    const int WarmFrames = 16, WarmBlocks = 26;
    readonly Stack<byte[]> frames = new(WarmFrames);
    readonly Stack<short[]> blocks = new();
    readonly Stack<VideoLayer[]> scenes = new();
    readonly int width, height, frameBytes, capacity;

    /// <summary>Why the worker last requested packed input for a VideoGpu packet or native VideoHlg scene.
    /// Null initially and after a GPU frame was accepted or skipped. Safe to read from another thread.</summary>
    /// <remarks>Reports the first handoff decision for the packet before any fallback copy or recomposition.
    /// Packed inputs, scenes with no GPU submission, dropped packets and errors before a decision leave it unchanged.</remarks>
    public GpuVideoDiagnostic? LastGpuReadbackDiagnostic => lastGpuReadback;

    /// <summary>Creates a queue with a fixed source format and bounded packet count.</summary>
    /// <remarks>Storage is reused across producer and sender threads. Larger bursts and inputs
    /// than previously seen can grow the working set up to the queue's high-water mark.</remarks>
    public MediaSendQueue(int width, int height, int capacity = 40)
    {
        if (width < 2 || height < 2 || ((width | height) & 1) != 0) throw new ArgumentOutOfRangeException(nameof(width));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        this.width = width; this.height = height; this.capacity = capacity;
        frameBytes = checked(width * height * 3 / 2);
        packets = new Queue<Packet>(Math.Min(capacity, 256));
        for (int i = 0; i < Math.Min(capacity, WarmBlocks); i++) blocks.Push(new short[2048]);
        for (int i = 0; i < Math.Min(capacity, WarmFrames); i++) scenes.Push(new VideoLayer[16]);
    }

    // Warm on the sender after returning the first packed frame to the pool.
    // Native submissions and worker-side readbacks never borrow producer buffers.
    void PrepareVideo()
    {
        // Cap the SDR reservation per output even when a larger queue is requested.
        int warm = Math.Min(Math.Min(WarmFrames, capacity), 24 * 1024 * 1024 / frameBytes);
        for (int i = 0; i < warm; i++)
        {
            lock (gate)
                if (state != State.Sending || frames.Count >= warm) return;
            var buffer = GC.AllocateUninitializedArray<byte>(frameBytes);
            lock (gate)
                if (state == State.Sending && frames.Count < warm) frames.Push(buffer);
        }
    }

    // Only exchange ownership under the lock. Copies, transforms and sink callbacks may
    // take much longer, and must never prevent a producer from queuing the next block.
    T[] Copy<T>(Stack<T[]> pool, ReadOnlySpan<T> source)
    {
        T[]? buffer;
        lock (gate) pool.TryPop(out buffer);
        if (buffer == null || buffer.Length < source.Length)
            buffer = GC.AllocateUninitializedArray<T>(source.Length);
        source.CopyTo(buffer);
        return buffer;
    }

    public void Video(TimeSpan time, ReadOnlySpan<byte> pixels) => VideoTrack(0, time, pixels);

    public void VideoTrack(byte trackId, TimeSpan time, ReadOnlySpan<byte> pixels)
    {
        if (state != State.Sending) return;
        if (pixels.Length != frameBytes) throw new ArgumentException("Expected one source NV12 frame.", nameof(pixels));
        Enqueue(new(time, pixels.Length, Video: Copy(frames, pixels), TrackId: trackId));
    }

    /// <summary>Copies an independent SDR frame already rendered at the track's encoder size.
    /// The program canvas and its resize or letterbox transform do not apply to this input.</summary>
    public void VideoTrack(byte trackId, TimeSpan time, ReadOnlySpan<byte> pixels, int trackWidth, int trackHeight)
    {
        if (state != State.Sending) return;
        ArgumentOutOfRangeException.ThrowIfZero(trackId);
        if (trackWidth < 2 || trackHeight < 2 || ((trackWidth | trackHeight) & 1) != 0 ||
            pixels.Length != checked(trackWidth * trackHeight * 3 / 2))
            throw new ArgumentException("Expected one track-sized NV12 frame.", nameof(pixels));
        Enqueue(new(time, pixels.Length, Video: Copy(frames, pixels), TrackId: trackId,
            TrackWidth: trackWidth, TrackHeight: trackHeight));
    }

    /// <summary>Queues an independent native reference. SDR frames may be resized on the worker.
    /// Packed P010 frames require SendHlg at the same dimensions.</summary>
    public void VideoGpu(TimeSpan time, GpuVideoFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (frame.Width != width || frame.Height != height ||
            frame.Format is not (VideoLayerFormat.Nv12Bt601 or VideoLayerFormat.P010HlgBt2020))
            throw new ArgumentException("GPU frame does not match the queue format.", nameof(frame));
        if (state != State.Sending)
        {
            Interlocked.Increment(ref GpuVideoCounters.QueueDrops);
            return;
        }
        var owned = frame.Retain();
        try
        {
            if (Enqueue(new(time, frame.ByteCount, Gpu: owned))) owned = null;
            else Interlocked.Increment(ref GpuVideoCounters.QueueDrops);
        }
        finally { owned?.Dispose(); }
    }

    // Raw receiver frames and scene overlays are immutable, unlike the SDR canvas.
    public void VideoHlg(TimeSpan time, ReadOnlySpan<VideoLayer> layers)
    {
        if (state == State.Sending) Enqueue(new(time, layers.Length, Hlg: Copy(scenes, layers)));
    }

    public void Audio(TimeSpan time, ReadOnlySpan<short> samples) => AudioTrack(0, time, samples);

    public void AudioTrack(byte trackId, TimeSpan time, ReadOnlySpan<short> samples)
    {
        if (state == State.Sending) Enqueue(new(time, samples.Length, Audio: Copy(blocks, samples), TrackId: trackId));
    }

    bool Enqueue(Packet packet)
    {
        lock (gate)
        {
            if (state != State.Sending) return false;
            if (packets.Count == capacity)
            {
                state = State.Overflow;
                Monitor.PulseAll(gate);
                return false;
            }
            packets.Enqueue(packet);
            Monitor.Pulse(gate);
            return true;
        }
    }

    public void Drain()
    {
        lock (gate)
        {
            if (state == State.Sending) state = State.Draining;
            Monitor.PulseAll(gate);
        }
    }

    /// <summary>Discards pending media, including a previously requested drain. An overflow error remains observable.</summary>
    public void Stop()
    {
        lock (gate)
        {
            if (state != State.Overflow) state = State.Stopped;
            Monitor.PulseAll(gate);
        }
        // Do not invoke native release callbacks while holding the producer lock.
        while (true)
        {
            Packet pending;
            lock (gate) if (!packets.TryDequeue(out pending)) return;
            if (pending.Gpu != null)
            {
                Interlocked.Increment(ref GpuVideoCounters.QueueDrops);
                pending.Gpu.Dispose();
            }
        }
    }

    private bool Take(CancellationTokenSource timeout, out Packet packet)
    {
        lock (gate)
        {
            while (true)
            {
                if (state == State.Overflow) break;
                if (state == State.Stopped) { packet = default; return false; }
                timeout.Token.ThrowIfCancellationRequested();
                if (packets.TryDequeue(out packet)) return true;
                if (state != State.Sending) return false;
                Monitor.Wait(gate);
            }
        }
        timeout.Cancel();
        throw new IOException("Publisher fell behind");
    }

    public void Send(IFormattedMediaMixerOutput sink, Task transportCompletion, MixerAudioFormat format, CancellationTokenSource timeout,
        TimeSpan limit, Action<int> setSeconds, int videoWidth = 0, int videoHeight = 0, MediaQueuedVideoTransform? transform = null) =>
        SendCore(sink, transportCompletion, format, timeout, limit, setSeconds, videoWidth, videoHeight, transform, null);

    /// <summary>Composes and consumes P010 on the encoder thread. No borrowed mapping crosses threads.</summary>
    public void SendHlg(IFormattedMediaMixerOutput sink, Task transportCompletion, MixerAudioFormat format,
        CancellationTokenSource timeout, TimeSpan limit, Action<int> setSeconds, HlgVideoOutput output)
    {
        ArgumentNullException.ThrowIfNull(output);
        SendCore(sink, transportCompletion, format, timeout, limit, setSeconds, output.Width, output.Height, null, output);
    }

    private void SendCore(IFormattedMediaMixerOutput sink, Task transportCompletion, MixerAudioFormat format,
        CancellationTokenSource timeout, TimeSpan limit, Action<int> setSeconds, int videoWidth, int videoHeight,
        MediaQueuedVideoTransform? transform, HlgVideoOutput? hlg)
    {
        ArgumentNullException.ThrowIfNull(sink); ArgumentNullException.ThrowIfNull(transportCompletion);
        ArgumentNullException.ThrowIfNull(format); ArgumentNullException.ThrowIfNull(timeout); ArgumentNullException.ThrowIfNull(setSeconds);
        int w = width, h = height;
        if (videoWidth == 0) videoWidth = w;
        if (videoHeight == 0) videoHeight = h;
        if (videoWidth < 2 || videoHeight < 2 || ((videoWidth | videoHeight) & 1) != 0) throw new ArgumentOutOfRangeException(nameof(videoWidth));
        bool transformVideo = hlg != null || transform != null;
        var resized = transformVideo || (videoWidth == w && videoHeight == h) ? null : new byte[checked(videoWidth * videoHeight * 3 / 2)];
        var compositor = new Nv12Compositor();
        double scale = Math.Min((double)videoWidth / w, (double)videoHeight / h);
        int fitWidth = Math.Max(2, (int)(w * scale) & ~1), fitHeight = Math.Max(2, (int)(h * scale) & ~1);
        int x = (videoWidth - fitWidth) / 2, y = (videoHeight - fitHeight) / 2;
        VideoLayer[] layers = new VideoLayer[1];
        TimeSpan? origin = null;
        bool firstVideo = true;
        byte[]? readback = null;
        try
        {
            timeout.CancelAfter(limit);
            // A single cancellation registration wakes the synchronous worker even on an empty queue.
            using var registration = timeout.Token.UnsafeRegister(static value =>
            {
                lock (value!) Monitor.PulseAll(value);
            }, gate);
            SendPackets();
        }
        // A clean transport close can also leave packets pending. The current packet
        // has already been released by SendPackets, and Stop owns only queued packets.
        finally { Stop(); }

        void SendPackets()
        {
            var stereo = format.Channels == 2 ? format : new MixerAudioFormat(format.SampleRate, 2);
            bool warmVideo = !ReportAudioTime && !transformVideo;
            while (Take(timeout, out var packet))
            {
                try
                {
                    if (transportCompletion.IsCompleted)
                    {
                        if (packet.Gpu != null) Interlocked.Increment(ref GpuVideoCounters.QueueDrops);
                        if (AllowCleanTransportStop && transportCompletion.IsCompletedSuccessfully) return;
                        throw new IOException("Transport closed");
                    }
                    origin ??= packet.Time;
                    var time = packet.Time - origin.Value;
                    // A destination joining between renders may receive audio before a
                    // picture whose frame boundary slightly predates that first block.
                    if ((firstVideo || packet.TrackId != 0) && packet.Audio == null)
                    {
                        if (packet.TrackId == 0) firstVideo = false;
                        if (time < TimeSpan.Zero) time = TimeSpan.Zero;
                    }
                    if (packet.Gpu is { } gpu)
                    {
                        bool hdr = gpu.Format == VideoLayerFormat.P010HlgBt2020;
                        bool resize = videoWidth != w || videoHeight != h;
                        bool convert = transform != null || (hlg != null) != hdr;
                        if (hdr && (resize || convert)) throw new InvalidOperationException("P010 requires an equal-size HLG destination.");
                        var reason = resize ? GpuVideoReadback.SizeMismatch :
                            convert ? GpuVideoReadback.TransformRequired :
                            sink is IGpuVideoOutput direct ? GpuVideoReadback.Submit(direct, time, gpu) : GpuVideoReadback.PackedInput;
                        lastGpuReadback = reason;
                        if (reason != null)
                        {
                            if (readback == null || readback.Length < gpu.ByteCount) readback = new byte[gpu.ByteCount];
                            if (!gpu.TryCopyTo(readback)) throw new NotSupportedException("GPU frame readback failed.");
                            if (hdr) sink.OnVideo(time, readback.AsSpan(0, gpu.ByteCount), w, h);
                            else SendPixels(readback, gpu.ByteCount, time);
                        }
                        setSeconds((int)time.TotalSeconds);
                    }
                    else if (packet.Hlg is { } scene)
                    {
                        SendLayers(scene.AsSpan(0, packet.Length), time, reportGpu: true);
                        setSeconds((int)time.TotalSeconds);
                    }
                    else if (packet.Video is { } video)
                    {
                        if (packet.TrackWidth == 0) SendPixels(video, packet.Length, time, packet.TrackId);
                        else if (!transformVideo && sink is IMediaTrackOutput tracks)
                            tracks.OnVideoTrack(packet.TrackId, time, video.AsSpan(0, packet.Length), packet.TrackWidth, packet.TrackHeight);
                        else throw new NotSupportedException("Independent video requires an SDR track sink.");
                        setSeconds((int)time.TotalSeconds);
                    }
                    else
                    {
                        var block = packet.Audio.AsSpan(0, packet.Length);
                        if (packet.TrackId == 0) sink.OnAudio(time, block, format);
                        else if (sink is IMediaTrackOutput tracks) tracks.OnAudioTrack(packet.TrackId, time, block, stereo);
                        else throw new NotSupportedException("The sink cannot route independent audio.");
                        if (ReportAudioTime) setSeconds((int)time.TotalSeconds);
                    }
                    if (state == State.Sending) timeout.CancelAfter(limit);
                }
                finally { Release(packet); }
                if (warmVideo && packet.Video != null && packet.TrackWidth == 0)
                {
                    warmVideo = false;
                    PrepareVideo();
                }
            }
        }

        void SendPixels(byte[] video, int length, TimeSpan time, byte id = 0)
        {
            if (id != 0 && (transformVideo || sink is not IMediaTrackOutput))
                throw new NotSupportedException("Independent video requires an SDR track sink.");
            void Forward(ReadOnlySpan<byte> pixels, int width, int height)
            {
                if (id == 0) sink.OnVideo(time, pixels, width, height);
                else ((IMediaTrackOutput)sink).OnVideoTrack(id, time, pixels, width, height);
            }
            if (transformVideo)
            {
                layers[0] = new(video.AsMemory(0, length), w, h, x & ~1, y & ~1, fitWidth, fitHeight);
                // A later native HLG submission cannot undo an earlier source readback.
                SendLayers(layers, time, reportGpu: false);
                layers[0] = default;
            }
            else if (resized == null) Forward(video.AsSpan(0, length), w, h);
            else
            {
                layers[0] = new(video.AsMemory(0, length), w, h, x & ~1, y & ~1, fitWidth, fitHeight);
                compositor.Compose(videoWidth, videoHeight, layers, resized);
                layers[0] = default;
                Forward(resized, videoWidth, videoHeight);
            }
        }

        void SendLayers(ReadOnlySpan<VideoLayer> scene, TimeSpan time, bool reportGpu)
        {
            if (hlg != null)
            {
                // Take the lease on the encoder worker. Queued scenes remain readable
                // after eviction and never hold up the decoder's native surface pool.
                if (sink is IGpuVideoOutput direct)
                {
                    using var input = hlg.RetainInput(scene, out bool composed);
                    if (input != null)
                    {
                        var reason = GpuVideoReadback.Submit(direct, time, input);
                        if (reportGpu) lastGpuReadback = reason;
                        if (reason == null) return;
                        if (composed) hlg.DeferNativeComposition();
                    }
                }
                hlg.ComposeSurface(scene, (sink, time), static (context, frame) =>
                    context.sink.OnVideo(context.time, frame.Pixels, frame.Width, frame.Height));
            }
            else if (transform != null)
                sink.OnVideo(time, transform(scene).Span, videoWidth, videoHeight);
            else throw new InvalidOperationException("Queued scene layers require a video transform.");
        }
    }

    void Release(Packet packet)
    {
        packet.Gpu?.Dispose();
        // A retained layer may keep an entire capture or image buffer alive.
        if (packet.Hlg != null) packet.Hlg.AsSpan(0, packet.Length).Clear();
        lock (gate)
        {
            if (state != State.Sending) return;
            if (packet.Video != null) frames.Push(packet.Video);
            if (packet.Audio != null) blocks.Push(packet.Audio);
            if (packet.Hlg != null) scenes.Push(packet.Hlg);
        }
    }

    public void Dispose()
    {
        Stop();
        lock (gate)
        {
            frames.Clear();
            blocks.Clear();
            scenes.Clear();
        }
    }
}

/// <summary>Composes queued immutable layers into a worker-owned video buffer consumed before returning.</summary>
public delegate ReadOnlyMemory<byte> MediaQueuedVideoTransform(ReadOnlySpan<VideoLayer> layers);
