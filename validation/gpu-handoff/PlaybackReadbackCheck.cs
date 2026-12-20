using System.Buffers;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HaishinKit.Codecs;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Mixer.Video;

// Use the real adapter with a synthetic decoder. Pixel contents change on every frame.
internal static class PlaybackReadbackCheck
{
    sealed class Picture(int size, byte value, bool hlg, bool fail) : GpuVideoFrame(size, size,
        hlg ? VideoLayerFormat.P010HlgBt2020 : VideoLayerFormat.Nv12Bt601, VideoSurfaceStorage.IOSurface)
    {
        public override GpuVideoFrame Retain() => new Picture(Width, value, hlg, fail);
        public override bool TryCopyTo(Span<byte> pixels)
        {
            pixels.Fill(value);
            return !fail;
        }
        public override void Dispose() { }
    }

    sealed class Input : IVideoDecoder
    {
        public void Drain() { }
        public void Push(ReadOnlySpan<byte> data, TimeSpan pts, TimeSpan? dts = null) { }
        public void Reset() { }
        public void Dispose() { }
    }

    public static void Run()
    {
        const int edge = 512, length = edge * edge * 3 / 2;
        byte[] scratch = new byte[length * 2];
        GpuVideoDecoderOutput send = null!;
        VideoLayer latest = default;
        VideoDecoderOutput receive = (frame, pts, duration) =>
            latest = new VideoLayer(frame.Pixels, edge, edge, 0, 0, edge, edge) { Format = frame.Format };
        IVideoDecoder Open(int capacity, int budget)
        {
            Func<GpuVideoDecoderOutput, VideoDecoderOutput, (IVideoDecoder, int)> open = (direct, host) =>
            {
                send = direct;
                return (new Input(), capacity);
            };
            return (IVideoDecoder)typeof(GpuPlaybackDecoderFactory)
                .GetMethod("CreatePlayback", BindingFlags.NonPublic | BindingFlags.Static)!
                .Invoke(null, [receive, open, budget])!;
        }
        // Exercise the old and new VA-API slot counts, the PTS limit, and a byte
        // budget smaller than a single P010 frame without requiring a GPU.
        foreach (var (capacity, budget, fps, expectedCount) in new[]
            { (12, int.MaxValue, 60, 12), (20, int.MaxValue, 60, 20), (20, int.MaxValue, 30, 11),
              (20, length * 5, 60, 2), (20, 1, 60, 1) })
        {
            using var window = Open(capacity, budget);
            VideoLayer first = default;
            for (int i = 0; i <= expectedCount; i++)
            {
                using var image = new Picture(edge, (byte)i, true, false);
                send(image, TimeSpan.FromTicks(i * TimeSpan.TicksPerSecond / fps), TimeSpan.Zero);
                if (i == 0) first = latest;
                using var retained = GpuPlaybackDecoderFactory.Retain(first);
                if ((retained != null) != (i < expectedCount))
                    throw new InvalidDataException($"Unexpected P010 eviction at frame {i}, capacity {capacity}, budget {budget}.");
            }
            if (first.Pixels.Span.ContainsAnyExcept((byte)0)) throw new InvalidDataException("Evicted P010 frame changed.");
        }
        Console.WriteLine("PASS: legacy and current GPU slot counts, P010 playback window and byte limits.");
        // A reordered HEVC burst at 15 fps can arrive before the first display tick.
        using (var burst = Open(20, int.MaxValue))
        {
            VideoLayer first = default;
            for (int i = 0; i < 12; i++)
            {
                using var image = new Picture(edge, (byte)i, false, false);
                send(image, TimeSpan.FromMilliseconds(i * 67), TimeSpan.FromMilliseconds(67));
                if (i == 0) first = latest;
            }
            using var retained = GpuPlaybackDecoderFactory.Retain(first);
            if (retained == null) throw new InvalidDataException("Lost the first picture in a 15 fps burst.");
            using var next = new Picture(edge, 12, false, false);
            send(next, TimeSpan.FromSeconds(1.1), TimeSpan.FromMilliseconds(100));
            using var expired = GpuPlaybackDecoderFactory.Retain(first);
            if (expired != null) throw new InvalidDataException("Low-rate playback exceeded one second.");
        }
        using var adapter = Open(1, int.MaxValue);

        [MethodImpl(MethodImplOptions.NoInlining)]
        VideoLayer Push(byte value, bool hlg = false, bool fail = false)
        {
            using var image = new Picture(edge, value, hlg, fail);
            send(image, TimeSpan.FromTicks(value), TimeSpan.FromTicks(1));
            GpuPlaybackDecoderFactory.CopyPixels(latest, scratch);
            if (!fail && scratch.AsSpan(0, image.ByteCount).ContainsAnyExcept(value))
                throw new InvalidDataException("Readback content mismatch.");
            return latest;
        }

        // The pool must never reclaim a live owner, an escaped span or a pin.
        var held = Push(10);
        var forSpan = Push(11);
        var forPin = Push(12);
        Push(13); // Both owners have now left the GPU window.
        var span = forSpan.Pixels.Span;
        using var pin = forPin.Pixels.Pin();
        forSpan = forPin = default;
        for (byte i = 14; i < 20; i++) Push(i);
        GC.Collect();
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (byte i = 20; i < 24; i++) Push(i);
        long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
        if (bytes >= length || span.ContainsAnyExcept((byte)11))
            throw new InvalidDataException($"Private buffers were not reused safely ({bytes} bytes).");
        GpuPlaybackDecoderFactory.CopyPixels(held with { Pixels = held.Pixels.Slice(1, 4) }, scratch.AsSpan(0, 4));
        if (scratch.AsSpan(0, 4).ContainsAnyExcept((byte)10)) throw new InvalidDataException("Slice changed.");
        CheckPin(pin);
        Console.WriteLine($"PASS: four private readbacks, {bytes} B allocated after collection, {4 * length} B of pixels; held memory, slice, span and pin.");

        var hlg = Push(24, true);
        using (var lease = GpuPlaybackDecoderFactory.Retain(hlg))
            if (lease?.Format != VideoLayerFormat.P010HlgBt2020) throw new InvalidDataException("P010 lease missing.");
        // Opacity forces parallel per-pixel CPU composition, including concurrent first access.
        var translucent = hlg with { Opacity = 254 };
        var expected = new byte[scratch.Length];
        var actual = new byte[scratch.Length];
        P010HlgCompositor.Compose(edge, edge, [translucent with { Pixels = scratch }], expected);
        P010HlgCompositor.Compose(edge, edge, [translucent], actual);
        if (!actual.AsSpan().SequenceEqual(expected))
            throw new InvalidDataException("Parallel HLG readback changed the composed pixels.");
        var black = Push(25, true, true);
        if (GpuPlaybackDecoderFactory.Retain(black) != null) throw new InvalidDataException("Failed P010 still retained.");
        adapter.Reset();
        adapter.Dispose();
        var words = MemoryMarshal.Cast<byte, ushort>(black.Pixels.Span);
        if (words[..(edge * edge)].ContainsAnyExcept((ushort)(64 << 6)) ||
            words[(edge * edge)..].ContainsAnyExcept((ushort)(512 << 6)) ||
            held.Pixels.Span.ContainsAnyExcept((byte)10) || hlg.Pixels.Span.ContainsAnyExcept((byte)24))
            throw new InvalidDataException("P010 failure, eviction or reset corrupted retained memory.");
        Console.WriteLine("PASS: native P010 lease, black on readback failure, mixed formats, reset and disposal.");
    }

    static unsafe void CheckPin(MemoryHandle pin)
    {
        if (*(byte*)pin.Pointer != 12) throw new InvalidDataException("Pinned memory changed.");
    }
}
