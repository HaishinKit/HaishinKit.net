using System.Reflection;
using HaishinKit.Codecs;
using HaishinKit.Codecs.MediaFoundation;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Mixer.Video;

// Run the actual Windows decoder's delivery logic without COM or a graphics device.
internal static class PlaybackColorCheck
{
    const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
    static readonly Assembly Sdk = typeof(MediaFoundationDxgiDecoder).Assembly;
    static readonly Type Color = Sdk.GetType("HaishinKit.Codecs.MediaFoundation.MfNv12Color", true)!;
    static readonly Type HostOutput = Sdk.GetType("HaishinKit.Codecs.AutomaticVideoDecoder+HostOutput", true)!;
    static readonly MethodInfo Deliver = Color.GetMethod("Deliver", Hidden)!;
    static object Host(VideoDecoderOutput output) =>
        Activator.CreateInstance(HostOutput, Hidden, null, [output], null)!;

    public static void Run(bool fullHd)
    {
        var select = Color.GetMethod("FromMediaType", BindingFlags.Static | BindingFlags.NonPublic)!;
        var pts = TimeSpan.FromTicks(813528);
        var duration = TimeSpan.FromTicks(166667);

        void ExpectRejection(uint matrix, uint range, bool strict)
        {
            try { select.Invoke(null, [matrix, range, strict]); }
            catch (TargetInvocationException e) when (e.InnerException is NotSupportedException) { return; }
            throw new InvalidDataException("Expected the NV12 media type to be rejected.");
        }

        void Check(uint matrix, uint range, byte[]? expected, bool failRead = false)
        {
            using var image = new Texture(failRead);
            var color = select.Invoke(null, [matrix, range, false]);
            int sent = 0;
            GpuVideoDecoderOutput gpu = (frame, time, span) =>
            {
                if (expected != null || frame != image || time != pts || span != duration)
                    throw new InvalidDataException("Unexpected direct DXGI delivery.");
                sent++;
            };
            VideoDecoderOutput host = (frame, time, span) =>
            {
                if (expected == null || !frame.Pixels.Span.SequenceEqual(expected) || frame.Width != 2 || frame.Height != 2 ||
                    frame.Format != VideoLayerFormat.Nv12Bt601 || time != pts || span != duration)
                    throw new InvalidDataException("Wrong NV12 conversion, layout or timing.");
                sent++;
            };
            long failures = GpuVideoStatistics.Capture().PlaybackReadbackFailures;
            Deliver.Invoke(color, [image, pts, duration, gpu, expected == null ? null : Host(host)]);
            if (sent != 1 || image.Reads != (expected == null ? 0 : 1) ||
                GpuVideoStatistics.Capture().PlaybackReadbackFailures != failures + (failRead ? 1 : 0))
                throw new InvalidDataException("Incorrect DXGI delivery, readback or failure count.");
            if (expected != null) ExpectRejection(matrix, range, true);
            else select.Invoke(null, [matrix, range, true]);
        }

        Check(0, 0, null);
        Check(2, 2, null);
        Check(1, 2, [16, 70, 134, 235, 85, 182]);
        Check(2, 1, [16, 71, 126, 235, 95, 174]);
        Check(1, 1, [22, 77, 132, 235, 90, 176]);
        Check(1, 1, [16, 16, 16, 16, 128, 128], failRead: true);
        ExpectRejection(4, 2, false);
        ExpectRejection(2, 3, false);
        Console.WriteLine("PASS: DXGI BT.709 and full-range playback, black on read failure, PTS and strict GPU rejection.");
        using var image = new Texture(false, 128, 72);
        using var resized = new Texture(false, 64, 36);
        PlaybackPictureReuseCheck.Run("DXGI full-range BT.709 fallback", output => Create(output, image, 25, resized), [0], [1]);
        if (fullHd) CheckFullHd();
    }

    // Keep the GPU playback adapter in the path to exercise its host ownership checks.
    static IVideoDecoder Create(VideoDecoderOutput output, Texture image, int fps, Texture? resized = null)
    {
        var period = TimeSpan.FromTicks(TimeSpan.TicksPerSecond / fps);
        Func<GpuVideoDecoderOutput, VideoDecoderOutput, (IVideoDecoder, int)> open =
            (gpu, host) => (new FallbackDecoder(image, resized, period, gpu, host), 20);
        return (IVideoDecoder)typeof(GpuPlaybackDecoderFactory)
            .GetMethod("CreatePlayback", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [output, open, image.ByteCount * 20, false])!;
    }

    static void CheckFullHd()
    {
        var sink = Sdk.GetType("HaishinKit.Playback.DecodedMediaPlayback", true)!;
        var playback = Activator.CreateInstance(sink, [48000, 2, TimeProvider.System])!;
        var queue = sink.GetMethod("QueueVideo", Hidden)!.CreateDelegate<VideoDecoderOutput>(playback);
        using var image = new Texture(false, 1920, 1080);
        using var decoder = Create(queue, image, 60);
        void Push(int i) => decoder.Push([0], TimeSpan.FromTicks(i * TimeSpan.TicksPerSecond / 60));
        for (int i = 0; i < 32; i++) Push(i);
        int gen2 = GC.CollectionCount(2);
        long bytes = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 32; i < 92; i++) Push(i);
        bytes = GC.GetAllocatedBytesForCurrentThread() - bytes;
        gen2 = GC.CollectionCount(2) - gen2;
        if (image.Reads != 92 || bytes > 60 * 4096)
            throw new InvalidDataException($"Incorrect DXGI host reuse: {image.Reads} reads, {bytes} B.");
        Console.WriteLine("PASS DXGI 1920x1080 full-range BT.709 host, " +
            $"60 pictures after warmup including reflection: {bytes} B, Gen2={gen2}.");
    }

    sealed class FallbackDecoder(Texture image, Texture? resized, TimeSpan period,
        GpuVideoDecoderOutput gpu, VideoDecoderOutput output) : IVideoDecoder
    {
        readonly object color = Activator.CreateInstance(Color, [true, true])!;
        readonly object host = Host(output);
        public void Push(ReadOnlySpan<byte> data, TimeSpan pts, TimeSpan? dts = null) =>
            Deliver.Invoke(color, [data[0] == 0 ? image : resized, pts, period, gpu, host]);
        public void Reset() { }
        public void Drain() { }
        public void Dispose() { }
    }

    public static void RunGpu(DxgiVideoDevice device)
    {
        const int width = 638, height = 368; // Last word has two samples.
        var data = new byte[width * height * 3 / 2];
        new Random(141).NextBytes(data);
        using var input = device.UploadNv12(width, height, data);
        var normalize = Color.GetMethod("Normalize", Hidden)!;
        foreach (var (full, bt709) in new[] { (true, false), (false, true), (true, true) })
        {
            var color = Activator.CreateInstance(Color, [full, bt709]);
            var expected = data.ToArray();
            normalize.Invoke(color, [expected, width, height]);
            int sent = 0;
            GpuVideoDecoderOutput gpu = (frame, time, span) =>
            {
                var actual = new byte[data.Length];
                if (frame is not DxgiNv12Frame image || !image.IsOnDevice(device) || !image.TryCopyTo(actual) ||
                    !actual.AsSpan().SequenceEqual(expected)) throw new InvalidDataException("GPU color mismatch.");
                sent++;
            };
            VideoDecoderOutput host = (_, _, _) => throw new InvalidDataException("Conversion used the CPU.");
            Deliver.Invoke(color, [input, TimeSpan.Zero, TimeSpan.FromTicks(123), gpu, Host(host)]);
            if (sent != 1) throw new InvalidDataException("Expected a single GPU picture.");
        }
        Console.WriteLine("PASS: D3D11 luma and chroma match host conversion for all SDR color combinations.");
    }

    sealed class Texture(bool failRead, int width = 2, int height = 2)
        : GpuVideoFrame(width, height, VideoLayerFormat.Nv12Bt601, VideoSurfaceStorage.DxgiTexture)
    {
        internal int Reads;
        public override GpuVideoFrame Retain() => throw new InvalidOperationException();
        public override bool TryCopyTo(Span<byte> destination)
        {
            Reads++;
            destination.Fill(96);
            if (failRead) throw new InvalidDataException("Simulated mapping failure.");
            ReadOnlySpan<byte> source = [0, 64, 128, 255, 90, 180];
            source.CopyTo(destination);
            return true;
        }
        public override void Dispose() { }
    }
}
