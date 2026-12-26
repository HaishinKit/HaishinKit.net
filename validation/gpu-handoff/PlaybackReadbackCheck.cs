using System.Buffers;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HaishinKit.Codecs;
using HaishinKit.Mixer.Screens;
using HaishinKit.Playback;
using HaishinKit.Streaming;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Mixer.Video;

// Use the real adapter with a synthetic decoder. Pixel contents change on every frame.
internal static partial class PlaybackReadbackCheck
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

    sealed class Input(Action<byte, TimeSpan>? push = null) : IVideoDecoder
    {
        public void Drain() { }
        public void Push(ReadOnlySpan<byte> data, TimeSpan pts, TimeSpan? dts = null) => push?.Invoke(data[0], pts);
        public void Reset() { }
        public void Dispose() { }
    }

    static IVideoDecoder Create(VideoDecoderOutput output,
        Func<GpuVideoDecoderOutput, VideoDecoderOutput, (IVideoDecoder, int)> open, int budget, bool previewOnly = false) =>
        (IVideoDecoder)typeof(GpuPlaybackDecoderFactory)
            .GetMethod("CreatePlayback", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [output, open, budget, previewOnly])!;

    // Use the same rent/fill/deliver pair as NVDEC, VA-API and VideoToolbox.
    static (Func<int, byte[]> Rent, VideoDecoderOutput Deliver) HostOutput(VideoDecoderOutput output)
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        var type = typeof(VideoCodec).Assembly.GetType("HaishinKit.Codecs.AutomaticVideoDecoder+HostOutput", true)!;
        var host = Activator.CreateInstance(type, flags, null, [output], null)!;
        return (type.GetMethod("Rent", flags)!.CreateDelegate<Func<int, byte[]>>(host),
            type.GetMethod("Deliver", flags)!.CreateDelegate<VideoDecoderOutput>(host));
    }

    static void CheckFallback(bool hlg)
    {
        const int edge = 512;
        int length = edge * edge * 3 / (hlg ? 1 : 2);
        var format = hlg ? VideoLayerFormat.P010HlgBt2020 : VideoLayerFormat.Nv12Bt601;
        var period = TimeSpan.FromMilliseconds(40);
        IVideoDecoder Open(VideoDecoderOutput output) => Create(output, (_, host) =>
        {
            var (rent, deliver) = HostOutput(host);
            return (new Input((value, pts) =>
            {
                var pixels = rent(length);
                pixels.AsSpan().Fill(value);
                deliver(new ScreenFrame(pixels, edge, edge) { Format = format }, pts, period);
            }), 20);
        }, length);
        PlaybackPictureReuseCheck.Run("Automatic GPU host fallback",
            output => AutomaticDecoderCheck.RequireGpu(Open, output, hlg), [42], hlg: hlg);

        // Mix an exported surface, owned pictures and borrowed arrays of exactly
        // the active rental size. Never claim a raw or multicast callback's array.
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        var type = typeof(MediaPlaybackClock).Assembly.GetType("HaishinKit.Playback.DecodedMediaPlayback")!;
        var playback = Activator.CreateInstance(type, [48000, 2, new Clock()])!;
        var queue = type.GetMethod(hlg ? "QueueHlgVideo" : "QueueVideo", flags)!.CreateDelegate<VideoDecoderOutput>(playback);
        long initial = GpuVideoStatistics.Capture().BufferedPlaybackBytes;
        GpuVideoDecoderOutput gpu = null!;
        VideoDecoderOutput host = null!;
        using var decoder = Create(queue, (direct, fallback) =>
        {
            gpu = direct;
            host = fallback;
            return (new Input(), 20);
        }, length);
        var owned = HostOutput(host);
        var custom = new byte[length];
        custom.AsSpan().Fill(254);
        ScreenFrame? saved = null;
        VideoDecoderOutput keep = (frame, _, _) => saved = frame;
        var multicast = HostOutput(keep + host);
        using var surface = new Picture(edge, 1, hlg, false);
        gpu(surface, TimeSpan.Zero, period);
        for (byte i = 1; i <= 64; i++)
        {
            var pts = period * i;
            if (i == 2) host(new ScreenFrame(custom, edge, edge) { Format = format }, pts, period);
            else
            {
                var route = i == 3 ? multicast : owned;
                var pixels = route.Rent(length);
                pixels.AsSpan().Fill(i);
                route.Deliver(new ScreenFrame(pixels, edge, edge) { Format = format }, pts, period);
            }
            long expected = initial + (pts <= TimeSpan.FromMilliseconds(340) ? length : 0);
            if (GpuVideoStatistics.Capture().BufferedPlaybackBytes != expected)
                throw new IOException("Host fallback changed the GPU retention window.");
        }
        if (custom.AsSpan().ContainsAnyExcept((byte)254) || saved == null || saved.Pixels.Span.ContainsAnyExcept((byte)3))
            throw new IOException("Recycled a raw or multicast host picture.");
    }

    sealed class Unbuffered(ScreenFrame picture) : IStreamPlayback
    {
        public ScreenFrame GetVideo() => picture;
        public ScreenAudioFrame? GetAudio(long firstSample, int samplesPerChannel) => null;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    sealed class Clock : TimeProvider
    {
        public long Ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Ticks;
    }

    // Keep distinct owners alive until warmup finishes, even if a collection
    // occurs while filling the decoder's weak readback cache.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static void WarmComposition(Func<byte, VideoLayer> push)
    {
        var owners = new VideoLayer[12];
        for (int i = 0; i < owners.Length; ++i) owners[i] = push((byte)(13 + i));
        GC.KeepAlive(owners);
    }

    public static void Run()
    {
        const int edge = 512, length = edge * edge * 3 / 2;
        byte[] scratch = new byte[length * 2];
        GpuVideoDecoderOutput send = null!;
        VideoLayer latest = default;
        VideoDecoderOutput receive = (frame, pts, duration) =>
            latest = new VideoLayer(frame.Pixels, edge, edge, 0, 0, edge, edge) { Format = frame.Format };
        IVideoDecoder Open(int capacity, int budget, bool previewOnly = false)
        {
            Func<GpuVideoDecoderOutput, VideoDecoderOutput, (IVideoDecoder, int)> open = (direct, host) =>
            {
                send = direct;
                return (new Input(), capacity);
            };
            return Create(receive, open, budget, previewOnly);
        }
        CheckNv12Composition();
        CheckHlgComposition();
        CheckFallback(hlg: false);
        CheckFallback(hlg: true);
        long initialBytes = GpuVideoStatistics.Capture().BufferedPlaybackBytes;
        void CheckBuffered(long expected)
        {
            long actual = GpuVideoStatistics.Capture().BufferedPlaybackBytes - initialBytes;
            if (actual != expected) throw new InvalidDataException($"Buffered {actual} playback bytes, expected {expected}.");
        }
        using (var preview = Open(1, length, previewOnly: true))
        using (var sink = new VideoPreviewOutput())
        using (var image = new Picture(edge, 7, false, false))
        {
            send(image, TimeSpan.Zero, TimeSpan.Zero);
            var stale = new HaishinKit.Mixer.Screens.ScreenFrame(latest.Pixels, edge, edge);
            var stable = typeof(PlaybackVideoReader).GetMethod("HasStableIdentity", BindingFlags.NonPublic | BindingFlags.Instance)!
                .CreateDelegate<Func<ScreenFrame, bool>>(new PlaybackVideoReader());
            if (!stable(stale) || stable(stale with { Alpha = new byte[edge * edge] }))
                throw new InvalidDataException("Unexpected picture identity for GPU playback.");
            send(image, TimeSpan.FromSeconds(1), TimeSpan.Zero);
            ((HaishinKit.Streaming.IStreamPlaybackOutput)sink).OnVideo(stale);
            if (sink.TryTake(out _, out _, out _)) throw new InvalidDataException("Expired preview was delivered.");
            try
            {
                _ = stale.Pixels.Span[0];
                throw new InvalidDataException("Preview eviction performed a CPU readback.");
            }
            catch (ObjectDisposedException) { }
            // The preview still holds its newest NV12 picture while a second decoder queues P010.
            using (var second = Open(1, length * 2))
            using (var p010 = new Picture(edge, 9, true, false))
            {
                send(p010, TimeSpan.Zero, TimeSpan.Zero);
                CheckBuffered(length + p010.ByteCount);
                second.Reset();
                CheckBuffered(length);
            }
        }
        CheckBuffered(0);
        Console.WriteLine("PASS: preview eviction skips CPU snapshots and drops expired pictures.");
        // Keep the retired wrappers reachable so the weak cache alone cannot
        // pass this test. Exercise eviction both before and after host access.
        foreach (int capacity in new[] { 1, 20 })
        {
            const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
            var clock = new Clock();
            var type = typeof(MediaPlaybackClock).Assembly.GetType("HaishinKit.Playback.DecodedMediaPlayback")!;
            var playback = Activator.CreateInstance(type, [48000, 2, clock])!;
            type.GetProperty("AllowVideoOnly", flags)!.SetValue(playback, true);
            var read = type.GetMethod("ReadVideo", flags, [typeof(PlaybackVideoReader)])!;
            var retain = type.GetMethod("ReadVideo", Type.EmptyTypes)!;
            var fast = new PlaybackVideoReader();
            var slow = new PlaybackVideoReader();
            var saved = receive;
            receive = type.GetMethod("QueueVideo", flags)!.CreateDelegate<VideoDecoderOutput>(playback);
            using var decoder = Open(capacity, length * capacity);
            receive = saved;
            var wrappers = new List<ScreenFrame>();
            ScreenFrame? borrowed = null, retained = null;
            byte first = 0, second = 0;
            long before = 0;
            for (int i = 1; i <= 100; i++)
            {
                clock.Ticks = i * TimeSpan.TicksPerSecond / 30;
                using var image = new Picture(edge, (byte)i, false, false);
                send(image, TimeSpan.FromTicks(clock.Ticks), TimeSpan.FromSeconds(1.0 / 30));
                if (read.Invoke(playback, [fast]) is not ScreenFrame shown) continue;
                wrappers.Add(shown);
                if (capacity == 20) _ = Peek(shown);
                if (i == 30)
                {
                    borrowed = (ScreenFrame)read.Invoke(playback, [slow])!;
                    first = Peek(borrowed);
                }
                if (i == 35)
                {
                    retained = (ScreenFrame)retain.Invoke(playback, null)!;
                    second = Peek(retained);
                }
                if (i == 50) before = GC.GetAllocatedBytesForCurrentThread();
            }
            if (before == 0 || GC.GetAllocatedBytesForCurrentThread() - before > length * 3L)
                throw new InvalidDataException("Synchronous GPU playback keeps allocating readback arrays.");
            decoder.Reset();
            type.GetMethod("Clear")!.Invoke(playback, null);
            if (first == 0 || second == 0 || first == second ||
                borrowed!.Pixels.Span.ContainsAnyExcept(first) || retained!.Pixels.Span.ContainsAnyExcept(second))
                throw new InvalidDataException("GPU playback recycled an outstanding picture.");
            var next = new ScreenFrame(new byte[6], 2, 2);
            if (!ReferenceEquals(fast.Read(new Unbuffered(next)), next) ||
                !MemoryMarshal.TryGetMemoryManager<byte, MemoryManager<byte>>(wrappers[^1].Pixels, out var previous) ||
                previous.GetType().GetProperty("Retired", flags)!.GetValue(previous) is not true)
                throw new InvalidDataException("Changing playback source kept the previous GPU picture.");
            GC.KeepAlive(wrappers);
            GC.KeepAlive(slow);
            byte Peek(ScreenFrame frame)
            {
                GpuPlaybackDecoderFactory.CopyPixels(new VideoLayer(frame.Pixels, edge, edge, 0, 0, edge, edge), scratch.AsSpan(0, length));
                return scratch[0];
            }
        }
        Console.WriteLine("PASS: synchronous GPU readback reuse, independent readers and retained public pictures.");
        foreach (var reset in new[] { true, false })
        {
            var sequence = Open(20, length * 12, previewOnly: true);
            using var sink = new VideoPreviewOutput();
            using var image = new Picture(edge, 42, false, false);
            send(image, TimeSpan.Zero, TimeSpan.FromMilliseconds(33));
            var queued = new ScreenFrame(latest.Pixels, edge, edge);
            sequence.Drain();
            if (reset) sequence.Reset();
            sequence.Dispose();
            ((IStreamPlaybackOutput)sink).OnVideo(queued);
            if (!sink.TryTake(out _, out var host, out _) || host?.Pixels.Span[0] != 42)
                throw new InvalidDataException("Sequence end discarded a queued picture.");
        }
        Console.WriteLine("PASS: queued pictures survive drain followed by reset or disposal.");
        // At UHD 60 Hz a 144 MiB pool fits just 12 frames. Simulate the
        // same byte pressure with smaller pictures and a real playback clock.
        foreach (var rate in new[] { 60, 25 })
        using (var limited = Open(20, length * 12, previewOnly: true))
        using (var sink = new VideoPreviewOutput())
        {
            var clock = new Clock();
            var type = typeof(MediaPlaybackClock).Assembly.GetType("HaishinKit.Playback.DecodedMediaPlayback")!;
            var playback = Activator.CreateInstance(type, [48000, 2, clock])!;
            type.GetProperty("AllowVideoOnly", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(playback, true);
            var read = type.GetMethod("ReadVideo", Type.EmptyTypes)!;
            var add = type.GetMethod("AddVideo")!;
            var audio = type.GetMethod("AddAudio")!;
            byte previous = 0;
            for (int i = 1; i <= 60; ++i)
            {
                clock.Ticks = i * TimeSpan.TicksPerSecond / rate;
                var pts = TimeSpan.FromTicks(clock.Ticks);
                var duration = TimeSpan.FromTicks(TimeSpan.TicksPerSecond / rate);
                // At 25 Hz audio starts 240 ms late and delays presentation
                // past the nominal 340 ms window, before the 24-slot queue fills.
                if (rate == 25 && i >= 7)
                    foreach (int delay in new[] { 240, 220 })
                        audio.Invoke(playback, [pts - TimeSpan.FromMilliseconds(delay), new short[1920]]);
                using var image = new Picture(edge, (byte)i, false, false);
                send(image, pts, duration);
                add.Invoke(playback, [pts, duration, new ScreenFrame(latest.Pixels, edge, edge), null]);
                if (read.Invoke(playback, null) is not ScreenFrame shown) continue;
                ((IStreamPlaybackOutput)sink).OnVideo(shown);
                if (!sink.TryTake(out var native, out var host, out _) || native != null || host == null)
                    throw new InvalidDataException("Presentation lost an early eviction.");
                previous = host.Pixels.Span[0];
            }
            if (previous < 40) throw new InvalidDataException($"Limited pool starved {rate} Hz playback.");
        }
        Console.WriteLine("PASS: 12-picture pool stays visible at 60 Hz and with late PCM at 25 Hz.");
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
                CheckBuffered(Math.Min(i + 1, expectedCount) * image.ByteCount);
                if (i == 0) first = latest;
                using var retained = GpuPlaybackDecoderFactory.Retain(first);
                if ((retained != null) != (i < expectedCount))
                    throw new InvalidDataException($"Unexpected P010 eviction at frame {i}, capacity {capacity}, budget {budget}.");
            }
            if (first.Pixels.Span.ContainsAnyExcept((byte)0)) throw new InvalidDataException("Evicted P010 frame changed.");
        }
        CheckBuffered(0);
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

        long failures = GpuVideoStatistics.Capture().PlaybackReadbackFailures;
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
        if (GpuVideoStatistics.Capture().PlaybackReadbackFailures != failures)
            throw new InvalidDataException("Successful P010 readback counted as failed.");
        var black = Push(25, true, true);
        if (GpuPlaybackDecoderFactory.Retain(black) != null) throw new InvalidDataException("Failed P010 still retained.");
        adapter.Reset();
        adapter.Dispose();
        var words = MemoryMarshal.Cast<byte, ushort>(black.Pixels.Span);
        if (words[..(edge * edge)].ContainsAnyExcept((ushort)(64 << 6)) ||
            words[(edge * edge)..].ContainsAnyExcept((ushort)(512 << 6)) ||
            held.Pixels.Span.ContainsAnyExcept((byte)10) || hlg.Pixels.Span.ContainsAnyExcept((byte)24))
            throw new InvalidDataException("P010 failure, eviction or reset corrupted retained memory.");
        if (GpuVideoStatistics.Capture().PlaybackReadbackFailures != failures + 1)
            throw new InvalidDataException("Expected one P010 readback failure through reset and disposal.");
        Console.WriteLine("PASS: native P010 lease, black on readback failure, mixed formats, reset and disposal.");
    }

    static unsafe void CheckPin(MemoryHandle pin)
    {
        if (*(byte*)pin.Pointer != 12) throw new InvalidDataException("Pinned memory changed.");
    }
}
