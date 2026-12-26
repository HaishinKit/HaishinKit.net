using System.Runtime.CompilerServices;
using HaishinKit.Mixer;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Mixer.Screens;
using HaishinKit.Mixer.Video;
using HaishinKit.Streaming;
using HaishinKit.Playback;

internal static partial class FrameLifetimeCheck
{
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "HaishinKit.Streaming.IBufferedVideoOutput.OnBufferedVideo")]
    static extern void OnBufferedVideo(VideoPreviewOutput preview, ScreenFrame frame);

    static ScreenFrame TakeCopy(VideoPreviewOutput preview)
    {
        if (!preview.TryTake(out var native, out var copy, out var time) || native != null || copy == null || time != null)
            throw new InvalidDataException("Expected a single packed playback picture.");
        return copy;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static (WeakReference<ScreenFrame>, WeakReference<ScreenFrame>) Transfer(VideoPreviewOutput preview, ScreenFrame? source = null)
    {
        source ??= new ScreenFrame(new byte[6], 2, 2);
        OnBufferedVideo(preview, source);
        return (new(source), new(TakeCopy(preview)));
    }

    static void CheckOutputReaders()
    {
        using var preview = new VideoPreviewOutput();
        using var screen = new MediaOutputScreenObject();
        var a = new PlaybackVideoReader();
        var b = new PlaybackVideoReader();
        var pixels = new byte[512 * 512 * 3 / 2];
        var alpha = new byte[512 * 512];
        var input = new ScreenFrame(pixels, 512, 512, alpha) { Format = VideoLayerFormat.Nv12SrgbBt601 };
        void Send(byte value)
        {
            pixels[0] = value;
            alpha[0] = (byte)(255 - value);
            ((IStreamPlaybackOutput)preview).OnVideo(input);
            ((IStreamPlaybackOutput)screen).OnVideo(input);
        }
        void Check(ScreenFrame? frame, byte value)
        {
            if (frame == null || frame.Format != input.Format ||
                frame.Pixels.Span[0] != value || frame.Alpha.Span[0] != 255 - value)
                throw new InvalidDataException("Output reader returned stale or overwritten planes.");
        }
        void Read(byte value)
        {
            if (!preview.TryTake(a, out var gpu, out var frame, out var time) || gpu != null || time != null)
                throw new InvalidDataException("Missing synchronous preview.");
            Check(frame, value);
            Check(screen.ReadFrame(b), value);
        }

        Send(1);
        var heldPreview = TakeCopy(preview);
        var heldScreen = screen.GetFrame(0);
        Send(2);
        var independent = screen.ReadFrame(new PlaybackVideoReader());
        Read(2);
        Send(2);
        Read(2);
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (byte i = 3; i < 35; i++)
        {
            Send(i);
            if (i % 3 == 0) Send(i);
            Read(i);
            if (preview.TryTake(out _, out _, out _)) throw new InvalidDataException("Preview taken twice.");
        }
        if (GC.GetAllocatedBytesForCurrentThread() - start >= pixels.Length)
            throw new InvalidDataException("Synchronous output allocated a full picture.");
        preview.Clear();
        screen.Clear();
        if (screen.ReadFrame(b) != null || preview.TryTake(a, out _, out _, out _))
            throw new InvalidDataException("Stale frame after Clear.");
        Check(heldPreview, 1);
        Check(heldScreen, 1);
        Check(independent, 2);

        var source = input with { Alpha = default };
        OnBufferedVideo(preview, source);
        ReadPreview();
        OnBufferedVideo(preview, source);
        var retained = TakeCopy(preview);
        pixels[0] = 77;
        OnBufferedVideo(preview, source with { });
        ReadPreview();
        if (retained.Pixels.Span[0] != 34) throw new InvalidDataException("Requeued writable storage escaped.");

        void ReadPreview()
        {
            if (!preview.TryTake(a, out _, out var frame, out _) || frame == null ||
                !frame.Alpha.IsEmpty || frame.Pixels.Span[0] != pixels[0])
                throw new InvalidDataException("Incorrect buffered preview.");
        }
    }

    static void CheckBufferedCpu()
    {
        CheckOutputReaders();
        CheckSlowPreview();
        const int edge = 512;
        using var preview = new VideoPreviewOutput();
        var bytes = new byte[edge * edge * 3 / 2];
        var source = new ScreenFrame(bytes, edge, edge) { Format = VideoLayerFormat.Nv12SrgbBt601 };
        OnBufferedVideo(preview, source);
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 64; i++) OnBufferedVideo(preview, source);
        var held = TakeCopy(preview);
        for (int i = 0; i < 64; i++)
        {
            OnBufferedVideo(preview, source);
            if (!ReferenceEquals(held, TakeCopy(preview))) throw new InvalidDataException("Re-copied a live CPU snapshot.");
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        if (allocated >= bytes.Length || preview.TryTake(out _, out _, out _))
            throw new InvalidDataException($"Repeated preview allocated {allocated} B or left another picture pending.");

        // The reader can reuse the same storage in a distinct, value-equal record.
        bytes[0] = 1;
        var next = source with { };
        OnBufferedVideo(preview, next);
        var second = TakeCopy(preview);
        if (second.Pixels.Span[0] != 1 || held.Pixels.Span[0] != 0 || second.Format != source.Format)
            throw new InvalidDataException("Reused pixels changed a held snapshot or hid a new picture.");
        preview.Clear();
        OnBufferedVideo(preview, next);
        if (ReferenceEquals(second, TakeCopy(preview))) throw new InvalidDataException("Clear kept the snapshot.");

        IStreamPlaybackOutput external = preview;
        external.OnVideo(next);
        bytes[0] = 2;
        external.OnVideo(next);
        bytes[0] = 3;
        if (TakeCopy(preview).Pixels.Span[0] != 2 || second.Pixels.Span[0] != 1)
            throw new InvalidDataException("Public playback callbacks shared mutable storage.");
        OnBufferedVideo(preview, next);
        if (TakeCopy(preview).Pixels.Span[0] != 3) throw new InvalidDataException("Replayed a stale buffered copy.");
        ((IMediaMixerOutput)preview).OnVideo(TimeSpan.FromSeconds(1), new byte[6], 2, 2);
        OnBufferedVideo(preview, next);
        if (TakeCopy(preview).Width != edge) throw new InvalidDataException("Mixer frame hid a playback frame.");

        byte[] alpha = [1, 2, 3, 4];
        var masked = new ScreenFrame(new byte[6], 2, 2, alpha);
        OnBufferedVideo(preview, masked);
        alpha[0] = 7;
        OnBufferedVideo(preview, masked);
        alpha[0] = 8;
        if (TakeCopy(preview).Alpha.Span[0] != 7) throw new InvalidDataException("Reused or borrowed an alpha plane.");

        var (_, collected) = Transfer(preview, next);
        GC.Collect();
        if (collected.TryGetTarget(out _)) throw new InvalidDataException("A live input pinned its transferred copy.");
        OnBufferedVideo(preview, next);
        if (TakeCopy(preview).Pixels.Span[0] != 3) throw new InvalidDataException("Lost a picture after collection.");
        var (borrowed, transferred) = Transfer(preview);
        GC.Collect();
        if (borrowed.TryGetTarget(out _) || transferred.TryGetTarget(out _))
            throw new InvalidDataException("Preview kept borrowed or transferred pictures alive.");
        GC.KeepAlive(preview);
        Console.WriteLine($"PASS: 128 repeated CPU preview notifications allocated {allocated} B, with safe transfer, reuse and collection.");
    }

    static void CheckSlowPreview()
    {
        const int width = 1920, height = 1080;
        using var preview = new VideoPreviewOutput();
        var bytes = new byte[width * height * 3 / 2];
        // Recycled decoder storage, distinct picture identities. Exclude source allocations.
        var inputs = Enumerable.Range(1, 60).Select(_ => new ScreenFrame(bytes, width, height)).ToArray();
        var held = new ScreenFrame[inputs.Length / 2];
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < inputs.Length; i++)
        {
            bytes.AsSpan().Fill((byte)i);
            OnBufferedVideo(preview, inputs[i]);
            OnBufferedVideo(preview, inputs[i]);
            if (i % 2 == 1) held[i / 2] = TakeCopy(preview);
        }
        long slow = GC.GetAllocatedBytesForCurrentThread() - before;
        // This notification republishes a shared snapshot, never a spare.
        OnBufferedVideo(preview, inputs[^1]);
        OnBufferedVideo(preview, inputs[0]);
        OnBufferedVideo(preview, inputs[1]);
        before = GC.GetAllocatedBytesForCurrentThread();
        foreach (var input in inputs)
        {
            bytes[0]++;
            OnBufferedVideo(preview, input);
        }
        long stalled = GC.GetAllocatedBytesForCurrentThread() - before;
        var last = TakeCopy(preview);
        if (last.Pixels.Span[0] != bytes[0]) throw new InvalidDataException("Stalled preview lost its newest picture.");
        preview.Clear();
        CheckNoPlaybackStorage(preview);
        for (int i = 0; i < held.Length; i++)
            if (held[i].Pixels.Span.ContainsAnyExcept((byte)(i * 2 + 1)))
                throw new InvalidDataException("Transferred or shared playback picture changed.");
        if (slow >= (held.Length + 2L) * bytes.Length || stalled >= bytes.Length)
            throw new InvalidDataException($"Slow preview allocated {slow} B and stalled preview allocated {stalled} B.");
        Console.WriteLine($"PASS: 1080p CPU playback preview allocated {slow} B for 60 inputs/30 takes and {stalled} B for 60 warmed replacements.");
    }

    static void CheckBufferedGpu(Frame frame, State state)
    {
        using var preview = new VideoPreviewOutput();
        using var lease = Borrow(frame, out var source);
        var packed = new ScreenFrame(new byte[frame.ByteCount], frame.Width, frame.Height);
        OnBufferedVideo(preview, packed);
        OnBufferedVideo(preview, packed with { });
        int retains = state.Retains;
        long replaced = GpuVideoStatistics.Capture().PreviewReplacements;
        for (int i = 0; i < 64; i++) OnBufferedVideo(preview, source);
        CheckNoPlaybackStorage(preview);
        if (state.Retains != retains + 1 || state.Live != 3 || GpuVideoStatistics.Capture().PreviewReplacements != replaced ||
            !preview.TryTake(out var first, out var cpu, out var time) || first == null || cpu != null || time != null)
            throw new InvalidDataException("Repeated GPU notifications replaced a pending lease.");
        using (first)
        {
            OnBufferedVideo(preview, source);
            if (state.Retains != retains + 2 || state.Live != 4) throw new InvalidDataException("Failed to reacquire a GPU image.");
            preview.Clear();
            if (state.Live != 3 || preview.TryTake(out _, out _, out _)) throw new InvalidDataException("Clear lost ownership.");
        }
        // A blocked device must let the consumer clear the queue, even before Retain returns.
        state.OnRetain = () =>
        {
            if (!Task.Run(preview.Clear).Wait(TimeSpan.FromSeconds(5)))
                throw new InvalidDataException("GPU retain blocked the preview consumer.");
        };
        OnBufferedVideo(preview, source);
        if (preview.SubmitGpuVideo(default, frame) != GpuVideoSubmission.Skipped)
            throw new InvalidDataException("Late mixer retain undid Clear.");
        state.OnRetain = null;
        if (state.Live != 2 || preview.TryTake(out _, out _, out _)) throw new InvalidDataException("Late retain undid Clear.");
        OnBufferedVideo(preview, source);
        preview.Dispose();
        OnBufferedVideo(preview, source);
        if (state.Live != 2 || state.Reads != 0 || preview.TryTake(out _, out _, out _))
            throw new InvalidDataException("Disposed preview leaked or read back a GPU image.");
    }

    static void CheckNoPlaybackStorage(VideoPreviewOutput preview)
    {
        if (typeof(VideoPreviewOutput).GetField("sparePlayback", PrivateInstance)!.GetValue(preview) != null ||
            typeof(VideoPreviewOutput).GetField("pendingPlayback", PrivateInstance)!.GetValue(preview) != null ||
            typeof(VideoPreviewOutput).GetField("sharedPlayback", PrivateInstance)!.GetValue(preview) != null)
            throw new InvalidDataException("Preview retained obsolete playback buffers.");
    }
}
