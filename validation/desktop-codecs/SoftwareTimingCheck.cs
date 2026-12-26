using HaishinKit.Codecs;
using HaishinKit.Codecs.Aom;
using HaishinKit.Streaming;

internal static class SoftwareTimingCheck
{
    internal static void RunAv1()
    {
        const VideoStreamCodec codec = VideoStreamCodec.Av1;
        var sdr = OperatingSystem.IsWindows() ? "libaom" :
            OperatingSystem.IsMacOS() ? "macos-software" : "linux-software";
        // 160x96 Main keyframes from Av1GpuPlayback, independent of encoder availability.
        CheckAv1Sdr(sdr, output => new VideoCodecRegistry().CreateDecoder(codec, output, sdr));
        Check("aom-hlg AV1", Convert.FromBase64String("EgAKDQAAAAO0/fNr5UJEgkEyFhAAgSAAAIAAILRKKB8aw8v6fX2/sI4="), [0x12, 0],
            output => new AomHlgDecoder().Create(codec, output));
    }

    internal static readonly byte[] Av1Sdr = Convert.FromBase64String("EgAKCgAAAAO0/fNr5AEyHxAAgCAAAIAAILRKKCMC+KFUnUX8tz0MGlmSJlZ4JWA=");

    internal static void CheckAv1Sdr(string name, Func<VideoDecoderOutput, IVideoDecoder> create) =>
        Check($"{name} AV1", Av1Sdr, [0x12, 0], create);

    internal static void RunVpx()
    {
        // 16x16 libvpx keyframes. Clear show_frame to decode without displaying a picture.
        foreach (var codec in new[] { VideoStreamCodec.Vp8, VideoStreamCodec.Vp9 })
        {
            bool vp8 = codec == VideoStreamCodec.Vp8;
            var key = Convert.FromBase64String(vp8 ? "EAIAnQEqEAAQAABHCIWFiIWEiAICAAwOYAD+aAA="
                : "gkmDQiAA8AD2ADgkHBgAAAAgAAAQv///3FNgDH////3EPDh////3EPAAAA==");
            byte[] hidden = [.. key];
            hidden[0] = (byte)(key[0] & ~(vp8 ? 0x10 : 0x02));
            Check($"libvpx {codec}", key, hidden,
                output => new VideoCodecRegistry().CreateDecoder(codec, output, "libvpx"));
        }
    }

    static void Check(string name, byte[] packet, byte[] hidden, Func<VideoDecoderOutput, IVideoDecoder> create)
    {
        const long fallback = 333_333;
        var frames = new List<(long Pts, long Duration)>();
        Action? onOutput = null;
        using var decoder = create((_, pts, duration) =>
        {
            frames.Add((pts.Ticks, duration.Ticks));
            onOutput?.Invoke();
        });
        void Picture(long pts, long duration)
        {
            decoder.Push(packet, TimeSpan.FromTicks(pts), TimeSpan.Zero);
            if (frames.Count != 1 || frames[0] != (pts, duration))
                throw new IOException($"{name} expected ({pts}, {duration}), got {string.Join(", ", frames)}.");
            frames.Clear();
        }

        void Reject<T>(Action action) where T : Exception
        {
            try { action(); }
            catch (T error) when (error.GetType() == typeof(T)) { return; }
            throw new IOException($"{name} expected {typeof(T).Name}.");
        }

        void EndInput()
        {
            decoder.Drain();
            decoder.Drain();
            Reject<InvalidOperationException>(() => decoder.Push(packet, TimeSpan.Zero));
            Reject<InvalidOperationException>(() => decoder.Push([], TimeSpan.Zero));
            if (frames.Count != 0) throw new IOException($"{name} unexpected output after drain.");
        }

        void CheckDisposed(IVideoDecoder closed)
        {
            Reject<ObjectDisposedException>(() => closed.Push(packet, TimeSpan.Zero));
            Reject<ObjectDisposedException>(() => closed.Push([], TimeSpan.Zero));
            Reject<ObjectDisposedException>(closed.Drain);
            Reject<ObjectDisposedException>(closed.Reset);
            closed.Dispose();
        }

        EndInput();
        decoder.Reset();
        Picture(0, fallback);
        decoder.Push(hidden, TimeSpan.FromTicks(100_000));
        if (frames.Count != 0) throw new IOException($"{name} unexpected picture from non-display packet.");
        Picture(666_666, 666_666); // 15 fps
        Picture(1_066_666, 400_000); // 25 fps
        Picture(1_233_333, 166_667); // 60 fps
        Picture(1_233_333, fallback);
        Picture(1_650_000, 416_667); // 24 fps
        Picture(1_983_333, 333_333); // 30 fps
        Picture(0, fallback);
        Picture(2_500_000, 2_500_000);
        Picture(5_000_001, fallback);
        Picture(long.MinValue, fallback);
        Picture(long.MaxValue, fallback);
        Picture(long.MinValue, fallback);
        EndInput();
        decoder.Reset();
        Picture(long.MinValue + 1, fallback);
        onOutput = decoder.Reset;
        Picture(long.MinValue + 2, 1);
        onOutput = decoder.Drain;
        Picture(long.MinValue + 3, fallback);
        Reject<InvalidOperationException>(() => decoder.Push(packet, TimeSpan.Zero));
        decoder.Reset();
        onOutput = decoder.Dispose;
        Picture(long.MinValue + 4, fallback);
        CheckDisposed(decoder);

        // Disposal must take precedence over a previously drained stream.
        using var ended = create((_, _, _) => throw new IOException($"{name} unexpected picture."));
        ended.Drain();
        ended.Dispose();
        CheckDisposed(ended);
        Console.WriteLine($"PASS {name} frame durations, discontinuities, drain, reset and disposal.");
    }
}
