using HaishinKit.Mixer;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Mixer.Screens;
using HaishinKit.Mixer.Video;

internal static class GpuFallbackCheck
{
    const int Size = 16, Length = Size * Size * 3 / 2;

    internal static void Run()
    {
        using var cpu = new VideoCompositor(VideoCompositorMode.Cpu);
        foreach (var backend in new IVideoCompositor?[] { null, new Nv12Compositor(), cpu })
            Check(backend);
        CheckLargeScene();
        CheckCustom();
    }

    static void CheckLargeScene()
    {
        // Frame overrides equality. Only repeated references may share a readback.
        var frames = Enumerable.Range(0, 256).Select(i => new Frame((byte)i)).ToArray();
        var layers = frames.Concat(frames).Select(f => new GpuVideoLayer(f, 0, 0, 2, 2)).ToArray();
        var mixer = new MediaMixer(Size, Size, new Nv12Compositor());
        var scratch = new byte[Length];
        for (int pass = 1; pass <= 3; pass++)
        {
            mixer.MixGpuVideo(layers, scratch, default);
            if (frames.Any(f => f.Reads != pass) || scratch[0] != 255)
                throw new InvalidDataException("Large scene lost a placement or reused pixels across calls.");
        }
        foreach (var frame in frames) frame.Dispose();
    }

    static void Check(IVideoCompositor? backend)
    {
        var mixer = new MediaMixer(Size, Size, backend);
        var reason = backend == null ? GpuVideoFailure.Unsupported : GpuVideoFailure.PackedInputRequired;
        var scratch = new byte[Length];
        var expected = new byte[Length];
        var sink = new Output();
        mixer.RegisterOutput(sink);
        var unreadable = new Counters { Fail = true };
        using var hidden = new Image(unreadable);
        using var first = new Frame(43);
        using var second = new Frame(182);
        var behind = new GpuVideoLayer(hidden, 0, 0, Size, Size);
        var background = new VideoLayer(first.Pixels, Size, Size, 0, 0, Size, Size) { Format = VideoLayerFormat.Nv12SrgbBt601 };
        var canvas = new GpuVideoLayer(first, background);
        var overlay = new VideoLayer(second.Pixels, Size, Size, 0, 0, Size, Size) { CornerRadius = 6 };
        var alpha = Enumerable.Range(0, Size * Size).Select(i => (byte)i).ToArray();
        VideoLayer Crop(int x) => new Screen([new ScreenObject(Guid.NewGuid(), "crop",
            ScreenPlacement.AspectFill(x, 0, 8, Size), _ => new(first.Pixels, Size, Size, alpha)
                { Format = VideoLayerFormat.Nv12SrgbBt601 }, Opacity: 167) { CornerRadius = 4 }]).VideoAt(0)[0];
        var crop = Crop(4);
        var clipped = Crop(Size);
        GpuVideoLayer[] scene = [behind, canvas, behind with { Opacity = 0 }, new(second, overlay),
            behind with { X = int.MaxValue - 1 }, new(hidden, clipped), new(first, crop)];
        new Nv12Compositor().Compose(Size, Size, [background, overlay, crop], expected);

        var before = GpuVideoStatistics.Capture().MixerCompositionFallbacks;
        if (mixer.MixGpuVideo(scene, scratch, TimeSpan.FromTicks(7), out var diagnostic) != 0 ||
            diagnostic?.Reason != reason || first.Reads != 1 || second.Reads != 1 || unreadable.Reads != 0 ||
            sink.Calls != 1 || sink.Time.Ticks != 7 || !scratch.AsSpan().SequenceEqual(expected))
            throw new InvalidDataException("NV12 fallback lost a placement, reread an image or copied a hidden layer.");

        foreach (bool empty in new[] { false, true })
        {
            scratch.AsSpan().Clear();
            mixer.MixGpuVideo(empty ? [] : [behind with { Opacity = 0 }], scratch, default, out diagnostic);
            if (diagnostic?.Reason != (empty ? null : reason) || unreadable.Reads != 0 ||
                scratch.AsSpan(0, Size * Size).ContainsAnyExcept((byte)16) ||
                scratch.AsSpan(Size * Size).ContainsAnyExcept((byte)128))
                throw new InvalidDataException("Empty or transparent fallback did not deliver NV12 black.");
        }
        if (sink.Calls != 3 || GpuVideoStatistics.Capture().MixerCompositionFallbacks != before + 2)
            throw new InvalidDataException("Incorrect fallback count or delivery count.");

        foreach (var invalid in new[] { default, behind with { X = 1 }, behind with { Alpha = new byte[1] },
            behind with { Format = VideoLayerFormat.Nv12Bt709 }, behind with { Alpha = scratch.AsMemory(1, Size * Size) } })
            Reject<ArgumentException>(() => mixer.MixGpuVideo([invalid, canvas], scratch, default));
        if (unreadable.Reads != 0 || first.Reads != 1 || sink.Calls != 3)
            throw new InvalidDataException("Invalid hidden layer reached readback or delivery.");

        // A masked or translucent canvas still needs its background.
        Reject<NotSupportedException>(() => mixer.MixGpuVideo([behind, canvas with { Alpha = alpha }], scratch, default));
        Reject<NotSupportedException>(() => mixer.MixGpuVideo([behind, canvas with { Opacity = 254 }], scratch, default));
        first.Reads = second.Reads = unreadable.Reads = 0;
        GpuVideoLayer[] failed = [canvas, new(first, crop), behind with { DrawWidth = 8 }];
        Reject<NotSupportedException>(() => mixer.MixGpuVideo(failed, scratch, default));
        unreadable.Error = new IOException();
        Reject<IOException>(() => mixer.MixGpuVideo(failed, scratch, default));
        sink.Fail = true;
        Reject<IOException>(() => mixer.MixGpuVideo(scene, scratch, default));
        sink.Fail = false;
        if (first.Reads != 3 || second.Reads != 1 || unreadable.Reads != 2 || unreadable.Live != 1 || sink.Calls != 4)
            throw new InvalidDataException("Failed fallback retried delivery or changed input ownership.");

        for (int i = 0; i < 16; i++) mixer.MixGpuVideo(scene, scratch, default);
        first.Reads = second.Reads = 0;
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 64; i++) mixer.MixGpuVideo(scene, scratch, default);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        if (allocated >= 1024 || first.Reads != 64 || second.Reads != 64 || !scratch.AsSpan().SequenceEqual(expected))
            throw new InvalidDataException($"Fallback retained or aliased pixels or allocated {allocated} B.");
        Console.WriteLine($"PASS: {backend?.GetType().Name ?? "Default"} NV12 fallback visibility, validation, shared readback, errors, {allocated} B for 64 frames.");
    }

    static void CheckCustom()
    {
        using var first = new Frame(43);
        using var second = new Frame(182);
        var hidden = new VideoLayer(first.Pixels, Size, Size, 0, 0, Size, Size);
        var canvas = hidden with { Pixels = second.Pixels };
        var transparent = canvas with { Opacity = 0, CornerRadius = 4, Format = VideoLayerFormat.Nv12SrgbBt601 };
        var custom = new Custom([hidden, canvas, transparent]);
        new MediaMixer(Size, Size, custom).MixGpuVideo([new(first, hidden), new(second, canvas), new(second, transparent)],
            new byte[Length], default, out var diagnostic);
        if (first.Reads != 1 || second.Reads != 2 || custom.Calls != 1 || diagnostic?.Reason != GpuVideoFailure.PackedInputRequired)
            throw new InvalidDataException("Custom compositor lost an input.");
    }

    static void Reject<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidDataException($"Expected {typeof(T).Name}.");
    }

    sealed class Frame(byte value) : GpuVideoFrame(Size, Size, VideoLayerFormat.Nv12Bt601, VideoSurfaceStorage.DxgiTexture)
    {
        public readonly byte[] Pixels = Enumerable.Repeat(value, Length).ToArray();
        public int Reads;
        // Equal objects may still own distinct pictures.
        public override bool Equals(object? other) => other is Frame;
        public override int GetHashCode() => 0;
        public override GpuVideoFrame Retain() => throw new InvalidOperationException();
        public override bool TryCopyTo(Span<byte> pixels)
        {
            Reads++;
            Pixels.CopyTo(pixels);
            return true;
        }
        public override void Dispose() { }
    }

    sealed class Output : IMediaMixerOutput
    {
        public int Calls;
        public TimeSpan Time;
        public bool Fail;
        public void OnVideo(TimeSpan time, ReadOnlySpan<byte> data, int width, int height)
        {
            Calls++;
            Time = time;
            if (Fail) throw new IOException();
        }
        public void OnAudio(TimeSpan time, ReadOnlySpan<short> samples, int sampleRate) => throw new InvalidOperationException();
    }

    sealed class Custom(VideoLayer[] expected) : IVideoCompositor
    {
        public int Calls;
        public void Compose(int width, int height, ReadOnlySpan<VideoLayer> layers, Span<byte> destination)
        {
            Calls++;
            if (layers.Length != expected.Length || layers[1].Pixels.Equals(layers[2].Pixels))
                throw new InvalidDataException("Custom compositor received filtered or shared inputs.");
            for (int i = 0; i < layers.Length; i++)
                if (layers[i] with { Pixels = expected[i].Pixels } != expected[i] ||
                    !layers[i].Pixels.Span.SequenceEqual(expected[i].Pixels.Span))
                    throw new InvalidDataException("Custom compositor input changed.");
        }
    }
}
