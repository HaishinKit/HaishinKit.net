using System.Reflection;
using HaishinKit.Mixer;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Mixer.Screens;
using HaishinKit.Mixer.Video;
using HaishinKit.Streaming;

// Exercise the managed ownership boundary without depending on a hardware decoder.
internal static partial class FrameLifetimeCheck
{
    const int Size = 16;
    const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    sealed class State
    {
        internal int Live, Retains, Reads, WrongWidthAt;
        internal bool FailRead;
        internal Action? OnRetain, OnRelease;
    }

    sealed class Frame : GpuVideoFrame
    {
        readonly State state;
        bool disposed;

        internal Frame(State state, VideoSurfaceStorage storage, VideoLayerFormat format, int width = Size)
            : base(width, Size, format, storage)
        {
            this.state = state;
            state.Live++;
        }

        public override GpuVideoFrame Retain()
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            state.OnRetain?.Invoke();
            return new Frame(state, Storage, Format, ++state.Retains == state.WrongWidthAt ? Size + 2 : Size);
        }

        public override bool TryCopyTo(Span<byte> destination)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            state.Reads++;
            destination.Fill(88);
            return !state.FailRead;
        }

        public override void Dispose()
        {
            if (disposed) throw new InvalidDataException("Released one reference twice.");
            disposed = true;
            state.Live--;
            state.OnRelease?.Invoke();
        }
    }

    public static void Run()
    {
        CheckBufferedCpu();
        CheckPlaybackRaces();
        CheckMixerCpu();
        CheckCoveredInputs();
        CheckCoveredOutputs();
        foreach (var storage in new[] { VideoSurfaceStorage.DxgiTexture, VideoSurfaceStorage.IOSurface,
            VideoSurfaceStorage.DmaBuf, VideoSurfaceStorage.VulkanBuffer })
        {
            var state = new State();
            using (var frame = new Frame(state, storage, VideoLayerFormat.Nv12Bt601))
            {
                CheckBufferedGpu(frame, state);
                CheckAttached(frame, state);
                if (state.Live != 1) throw new InvalidDataException("Attached input escaped.");
                CheckQueue(frame, state);
            }
            using (var frame = new Frame(state, storage, VideoLayerFormat.P010HlgBt2020))
                CheckHlg(frame, state);
            if (state.Live != 0) throw new InvalidDataException($"Leaked {storage} reference.");
        }
        Console.WriteLine("PASS: buffered GPU preview retains once while pending, reacquires after transfer and drops late submissions.");
        Console.WriteLine("PASS: single preview retain, failed delivery and partial scene cleanup for four simulated storage types.");
        Console.WriteLine("PASS: late preview release outside lock and send queue cleanup on startup failure or clean transport close.");
        Console.WriteLine("PASS: failed HLG submission releases the worker reference without readback or replay.");
        Console.WriteLine("PASS: queued SDR conversion and native P010 readback, skip and acceptance for GPU packets and HLG scenes.");
    }

    static IDisposable Borrow(Frame frame, out ScreenFrame picture)
    {
        var borrow = typeof(GpuPlaybackDecoderFactory).GetMethod("BorrowFrame", BindingFlags.NonPublic | BindingFlags.Static)!;
        object?[] args = [frame, ReadOnlyMemory<byte>.Empty, null];
        var lease = (IDisposable)borrow.Invoke(null, args)!;
        picture = (ScreenFrame)args[2]!;
        return lease;
    }

    static void CheckAttached(Frame frame, State state)
    {
        using var lease = Borrow(frame, out var picture);
        var mixer = new MediaMixer(Size, Size);
        mixer.AttachVideo(0, _ => picture);
        mixer.StartRunning();
        var fallback = new byte[frame.ByteCount];
        int before = state.Retains;
        if (!mixer.TryMixAttachedGpuVideo(0, fallback, default, out var preview) ||
            preview == null || state.Retains != before + 1 || state.Live != 3)
            throw new InvalidDataException("Single input lost its direct reference.");
        preview.Dispose();
        var error = new Sink(true, fail: true);
        mixer.RegisterOutput(error);
        try { mixer.TryMixAttachedGpuVideo(1, fallback, default, out preview); throw new InvalidDataException("Lost sink error."); }
        catch (InvalidOperationException) when (error.Gpu == 1) { }
        if (preview != null || state.Live != 2) throw new InvalidDataException("Failed delivery retained a preview.");
        mixer.UnregisterOutput(error);

        // A misbehaving source returns the wrong dimensions for the second layer.
        // Both its new reference and the already accepted first layer must be released.
        mixer.AttachVideo(1, _ => picture, opacity: 128);
        state.WrongWidthAt = state.Retains + 2;
        try { mixer.TryMixAttachedGpuVideo(2, fallback, default, out preview); throw new InvalidDataException("Bad size accepted."); }
        catch (ArgumentException) when (state.Retains == state.WrongWidthAt) { }
        if (state.Live != 2 || state.Reads != 0) throw new InvalidDataException("Failed attachment retained an image.");
        var host = new ScreenFrame(new byte[frame.ByteCount], Size, Size);
        mixer.AttachVideo(1, _ => host);
        if (!mixer.TryMixAttachedGpuVideo(3, fallback, default, out preview) || preview != null || state.Live != 2 ||
            state.Reads != 0 || fallback.AsSpan().ContainsAnyExcept((byte)0))
            throw new InvalidDataException("Opaque CPU fallback read a hidden GPU layer or retained an image.");
        mixer.AttachVideo(1, _ => host, opacity: 128);
        if (!mixer.TryMixAttachedGpuVideo(4, fallback, default, out preview) || preview != null || state.Live != 2 ||
            state.Reads != 1 || fallback.AsSpan().ContainsAnyExcept((byte)44))
            throw new InvalidDataException("Partially retained scene failed CPU fallback.");
        mixer.StopRunning();
    }

    static void CheckCoveredInputs()
    {
        using var auto = new VideoCompositor();
        foreach (var compositor in new IVideoCompositor?[] { null, auto, new Nv12Compositor() })
        {
            var back = new State();
            var front = new State();
            using var hidden = new Frame(back, VideoSurfaceStorage.DmaBuf, VideoLayerFormat.Nv12Bt601);
            using var visible = new Frame(front, VideoSurfaceStorage.IOSurface, VideoLayerFormat.Nv12Bt601);
            using var hiddenLease = Borrow(hidden, out var background);
            using var visibleLease = Borrow(visible, out var foreground);
            var fallback = new byte[visible.ByteCount];
            var host = new ScreenFrame(new byte[visible.ByteCount], Size, Size);
            int pulls = 0;
            var mixer = new MediaMixer(Size, Size, compositor);
            mixer.AttachVideo(0, _ => { pulls++; return foreground; }, zIndex: 1);
            mixer.AttachVideo(1, _ => { pulls++; return host; });
            mixer.AttachVideo(2, _ => { pulls++; return background; });
            mixer.StartRunning();
            int retains = back.Retains;
            if (!mixer.TryMixAttachedGpuVideo(0, fallback, default, out var preview) || pulls != 3 ||
                back.Retains != retains || back.Reads != 0 || back.Live != 2)
                throw new InvalidDataException("Covered inputs were pulled twice or acquired for composition.");
            using (preview)
            {
                if (compositor is Nv12Compositor)
                {
                    if (preview != null || front.Reads != 1 || fallback.AsSpan().ContainsAnyExcept((byte)88))
                        throw new InvalidDataException("Explicit NV12 composition was bypassed.");
                }
                else if (preview?.Storage != visible.Storage || front.Reads != 0 || front.Live != 3 ||
                    fallback.AsSpan().ContainsAnyExcept((byte)0))
                    throw new InvalidDataException("Covered layers prevented direct preview.");
            }
            foreach (var invalid in new[] { host with { Pixels = fallback }, host with { Alpha = new byte[1] },
                host with { Format = VideoLayerFormat.P010HlgBt2020 } })
            {
                mixer.AttachVideo(1, _ => invalid);
                try
                {
                    mixer.TryMixAttachedGpuVideo(1, fallback, default, out preview);
                    preview?.Dispose();
                    throw new InvalidDataException("Invalid covered input accepted.");
                }
                catch (ArgumentException) { }
            }
            mixer.StopRunning();
            if (front.Live != 2 || back.Live != 2) throw new InvalidDataException("Covered scene retained a frame.");
        }
        Console.WriteLine("PASS: covered inputs validated without readback, direct default/Auto preview and explicit NV12 CPU composition.");
    }

    sealed class PackedReceiver(bool black) : IFormattedMediaMixerOutput
    {
        internal int Received;
        public void OnVideo(TimeSpan time, ReadOnlySpan<byte> data, int width, int height)
        {
            int y = width * height;
            if (data[..y].ContainsAnyExcept(black ? (byte)16 : (byte)88) ||
                data[y..].ContainsAnyExcept(black ? (byte)128 : (byte)88))
                throw new InvalidDataException("Partial playback readback reached a receiver.");
            Received++;
        }
        public void OnAudio(TimeSpan time, ReadOnlySpan<short> samples, HaishinKit.Mixer.Audio.MixerAudioFormat format) =>
            throw new InvalidOperationException();
    }

    static void CheckCoveredOutputs()
    {
        foreach (var (fail, expire) in new[] { (false, false), (true, false), (false, true) })
        {
            var state = new State { FailRead = fail };
            using var frame = new Frame(state, VideoSurfaceStorage.IOSurface, VideoLayerFormat.Nv12Bt601);
            using var lease = Borrow(frame, out var picture);
            var mixer = new MediaMixer(Size, Size);
            var host = new ScreenFrame(new byte[frame.ByteCount], Size, Size);
            mixer.AttachVideo(0, _ => host);
            mixer.AttachVideo(1, _ => picture, zIndex: 1);
            var first = new PackedReceiver(fail);
            var second = new PackedReceiver(fail);
            if (expire)
            {
                // The preview retains first, then a GPU sink retains it and releases the source.
                int retains = 0;
                state.OnRetain = () => { if (++retains == 2) lease.Dispose(); };
                mixer.RegisterOutput(new Sink(true));
            }
            mixer.RegisterOutput(first);
            mixer.RegisterOutput(second);
            mixer.StartRunning();
            var fallback = new byte[frame.ByteCount];
            int deliveries = expire ? 1 : 2;
            for (int i = 0; i < deliveries; i++)
            {
                Array.Clear(fallback);
                mixer.TryMixAttachedGpuVideo(i, fallback, default, out var preview);
                preview?.Dispose();
            }
            mixer.StopRunning();
            if (first.Received != deliveries || second.Received != deliveries || state.Reads != 1 ||
                expire && state.Live != 1)
                throw new InvalidDataException("Packed receivers did not share the foreground readback.");
        }
    }

    static void CheckHlg(Frame frame, State state)
    {
        using var lease = Borrow(frame, out var picture);
        using var queue = new MediaSendQueue(Size, Size);
        using var timeout = new CancellationTokenSource();
        using var output = new HlgVideoOutput(Size, Size, VideoStreamCodec.Av1, VideoCompositorMode.Cpu)
            { PreferGpuFrames = true };
        int reads = state.Reads;
        // Vulkan buffers require a Vulkan worker for scene composition. Exercise direct queueing instead.
        if (frame.Storage == VideoSurfaceStorage.VulkanBuffer) queue.VideoGpu(default, frame);
        else queue.VideoHlg(default, [new VideoLayer(picture.Pixels, Size, Size, 0, 0, Size, Size) { Format = picture.Format }]);
        queue.Drain();
        var sink = new Sink(true, fail: true);
        try
        {
            queue.SendHlg(sink, new TaskCompletionSource().Task, new(48000, 2), timeout, TimeSpan.FromSeconds(5), _ => { }, output);
            throw new InvalidDataException("Lost HLG consumer error.");
        }
        catch (InvalidOperationException) when (sink.Gpu == 1) { }
        if (state.Live != 2 || state.Reads != reads || sink.Host != 0 || queue.LastGpuReadbackDiagnostic != null)
            throw new InvalidDataException("HLG failure retained a native image or triggered replay.");

        using var decisions = new MediaSendQueue(Size, Size);
        using (var sdr = new Frame(state, frame.Storage, VideoLayerFormat.Nv12Bt601))
            decisions.VideoGpu(default, sdr);
        decisions.VideoGpu(TimeSpan.FromSeconds(1), frame);
        decisions.VideoGpu(TimeSpan.FromSeconds(2), frame);
        for (int i = 3; i <= 4; i++)
        {
            if (frame.Storage == VideoSurfaceStorage.VulkanBuffer) decisions.VideoGpu(TimeSpan.FromSeconds(i), frame);
            else decisions.VideoHlg(TimeSpan.FromSeconds(i), [new VideoLayer(picture.Pixels, Size, Size, 0, 0, Size, Size) { Format = picture.Format }]);
        }
        decisions.Drain();
        var target = new HlgSink();
        List<GpuVideoFailure?> reasons = [];
        List<GpuVideoDiagnostic?> composition = [];
        decisions.SendHlg(target, new TaskCompletionSource().Task, new(48000, 2), timeout, TimeSpan.FromSeconds(5),
            _ =>
            {
                reasons.Add(decisions.LastGpuReadbackDiagnostic?.Reason);
                composition.Add(output.LastGpuCompositionDiagnostic);
            }, output);
        if (state.Live != 2 || target.Gpu != 4 || target.Host != 3 ||
            reasons is not [GpuVideoFailure.OutputTransformRequired, GpuVideoFailure.OutputRequestedReadback,
                null, GpuVideoFailure.OutputRequestedReadback, null])
            throw new InvalidDataException("HLG queue lost an output decision or replayed a submission.");
        // The SDR conversion needs the explicit CPU compositor. Direct GPU packets leave that decision alone.
        // An unmodified P010 scene clears it even when the sink subsequently requests a readback.
        int packed = frame.Storage == VideoSurfaceStorage.VulkanBuffer ? 5 : 3;
        if (composition.Take(packed).Any(d => d is not { Stage: GpuVideoStage.Composition, Reason: GpuVideoFailure.PackedInputRequired }) ||
            composition.Skip(packed).Any(d => d != null))
            throw new InvalidDataException("HLG composition and output readback were conflated.");

        if (frame.Storage == VideoSurfaceStorage.VulkanBuffer)
        {
            using var incompatible = new MediaSendQueue(Size, Size);
            incompatible.VideoHlg(default, [new VideoLayer(picture.Pixels, Size, Size, 0, 0, Size, Size) { Format = picture.Format }]);
            incompatible.Drain();
            incompatible.SendHlg(target, new TaskCompletionSource().Task, new(48000, 2), timeout, TimeSpan.FromSeconds(5), _ => { }, output);
            if (state.Live != 2 || target.Host != 4 || incompatible.LastGpuReadbackDiagnostic != null ||
                output.LastGpuCompositionDiagnostic is not { Stage: GpuVideoStage.Composition, Reason: GpuVideoFailure.Unsupported })
                throw new InvalidDataException("Incompatible Vulkan scene lost its diagnostic or lifetime.");
        }
    }

    sealed class HlgSink : IFormattedMediaMixerOutput, IGpuVideoOutput
    {
        internal int Gpu, Host;
        public GpuVideoSubmission SubmitGpuVideo(TimeSpan time, GpuVideoFrame frame)
        {
            if (time != TimeSpan.FromSeconds(++Gpu) || frame.Format != VideoLayerFormat.P010HlgBt2020)
                throw new InvalidDataException("HLG submission lost its format or timestamp.");
            return Gpu switch { 2 => GpuVideoSubmission.Skipped, 4 => GpuVideoSubmission.Accepted, _ => GpuVideoSubmission.Readback };
        }
        public void OnVideo(TimeSpan time, ReadOnlySpan<byte> data, int width, int height)
        {
            if (data.Length != Size * Size * 3) throw new InvalidDataException("Expected packed P010.");
            Host++;
        }
        public void OnAudio(TimeSpan time, ReadOnlySpan<short> samples, HaishinKit.Mixer.Audio.MixerAudioFormat format) =>
            throw new InvalidOperationException();
    }

    static void CheckQueue(Frame frame, State state)
    {
        using var preview = new VideoPreviewOutput();
        var gate = typeof(VideoPreviewOutput).GetField("gate", PrivateInstance)!.GetValue(preview)!;
        state.OnRetain = preview.Dispose;
        state.OnRelease = () =>
        {
            if (Monitor.IsEntered(gate)) throw new InvalidDataException("Released a late preview under the consumer lock.");
        };
        if (preview.SubmitGpuVideo(default, frame) != GpuVideoSubmission.Skipped || state.Live != 1)
            throw new InvalidDataException("Disposed preview accepted a frame.");
        state.OnRetain = null;
        state.OnRelease = null;
        if (preview.SubmitGpuVideo(default, frame) != GpuVideoSubmission.Skipped || state.Live != 1)
            throw new InvalidDataException("Late GPU submission revived a disposed preview.");

        foreach (bool clean in new[] { false, true })
        {
            using var queue = new MediaSendQueue(Size, Size, 2);
            using var timeout = new CancellationTokenSource();
            typeof(MediaSendQueue).GetProperty("AllowCleanTransportStop", PrivateInstance)!.SetValue(queue, clean);
            queue.VideoGpu(default, frame);
            queue.VideoGpu(default, frame);
            if (!clean) timeout.Dispose();
            try
            {
                queue.Send(new Sink(true), Task.CompletedTask, new(48000, 2), timeout, TimeSpan.FromSeconds(5), _ => { });
                if (!clean) throw new InvalidDataException("Sender ignored invalid cancellation source.");
            }
            catch (ObjectDisposedException) when (!clean) { }
            if (state.Live != 1) throw new InvalidDataException("Sender exit retained pending images.");
        }
    }
}
