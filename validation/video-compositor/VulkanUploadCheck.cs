using System.Reflection;
using HaishinKit.Codecs;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Mixer.Video;

// Run through the real playback adapter and Vulkan upload path without a hardware decoder.
static class VulkanUploadCheck
{
    sealed class Picture(byte value, bool hlg) : GpuVideoFrame(256, 256,
        hlg ? VideoLayerFormat.P010HlgBt2020 : VideoLayerFormat.Nv12Bt601, VideoSurfaceStorage.IOSurface)
    {
        public override GpuVideoFrame Retain() => new Picture(value, hlg);
        public override bool TryCopyTo(Span<byte> pixels) { pixels.Fill(value); return true; }
        public override void Dispose() { }
    }

    sealed class Input : IVideoDecoder
    {
        public void Push(ReadOnlySpan<byte> data, TimeSpan pts, TimeSpan? dts = null) { }
        public void Drain() { }
        public void Reset() { }
        public void Dispose() { }
    }

    internal static void Run(VideoCompositor gpu, bool hlg)
    {
        const int width = 64, height = 36, count = 6;
        var background = new VideoLayer(new byte[] { 84, 84, 84, 84, 128, 128 }, 2, 2, 0, 0, width, height);
        var overlay = new VideoLayer(default, 256, 256, 8, 2, 48, 32, 192)
            { Format = hlg ? VideoLayerFormat.P010HlgBt2020 : VideoLayerFormat.Nv12Bt601 };
        int bytes = overlay.Width * overlay.Height * 3 / (hlg ? 1 : 2);
        VideoLayer[] layers = [background, overlay];
        GpuVideoDecoderOutput send = null!;
        VideoDecoderOutput receive = (frame, _, _) => layers[1] = overlay with { Pixels = frame.Pixels };
        Func<GpuVideoDecoderOutput, VideoDecoderOutput, (IVideoDecoder, int)> open =
            (gpu, _) => { send = gpu; return (new Input(), 1); };
        using var decoder = (IVideoDecoder)typeof(GpuPlaybackDecoderFactory)
            .GetMethod("CreatePlayback", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, [receive, open, bytes, false])!;

        static byte Sample(int i) => i % 2 == 0 ? (byte)64 : (byte)192;

        void Render(byte[] target)
        {
            if (hlg) gpu.ComposeHlg(width, height, layers, target);
            else gpu.Compose(width, height, layers, target);
        }
        var actual = new byte[width * height * 3 / (hlg ? 1 : 2)];
        byte[][] reference = [new byte[actual.Length], new byte[actual.Length]];
        byte[] pixels = new byte[bytes];
        layers[1] = overlay with { Pixels = pixels };
        for (int i = 0; i < 2; i++)
        {
            pixels.AsSpan().Fill(Sample(i));
            Render(reference[i]);
        }

        if (reference[0].AsSpan().SequenceEqual(reference[1]))
            throw new InvalidDataException("The Vulkan overlay had no visible effect.");

        void Check(int i)
        {
            using var frame = new Picture(Sample(i), hlg);
            send(frame, TimeSpan.FromTicks(i), TimeSpan.FromTicks(1));
            Render(actual);
            if (!actual.AsSpan().SequenceEqual(reference[i % 2]))
                throw new InvalidDataException("Playback overlay differs from an uploaded array.");
        }

        // Keep the warmup images live until the cache has enough entries even under GC pressure.
        var warmup = new VideoLayer[count + 1];
        for (int i = 0; i < warmup.Length; i++)
        {
            Check(i);
            warmup[i] = layers[1];
        }
        Array.Clear(warmup);
        GC.Collect();
        var start = GpuVideoStatistics.Capture();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < count; i++) Check(warmup.Length + i);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        var end = GpuVideoStatistics.Capture();
        if (allocated >= bytes)
            throw new InvalidDataException($"Vulkan playback overlay kept allocating readback buffers ({allocated} B).");
        if (end.FrameUploads - start.FrameUploads != 2 * count ||
            end.PlaybackReuploads - start.PlaybackReuploads != count ||
            end.FrameReadbacks - start.FrameReadbacks != count || end.GpuCopies != start.GpuCopies)
            throw new InvalidDataException("Unexpected Vulkan overlay transfers.");
        Console.WriteLine($"PASS: {count} {overlay.Format} Vulkan playback uploads, {allocated} B allocated.");

        // Present a real Vulkan picture through the playback adapter. A hidden picture
        // must neither select its device nor be copied back into the upload buffer.
        using var picture = gpu.TryComposeVulkanFrame(width, height, [background])
            ?? throw new IOException("Failed to create a Vulkan playback picture.");
        send(picture, TimeSpan.FromSeconds(1), TimeSpan.FromTicks(1));
        var canvas = new VideoLayer(new byte[actual.Length], width, height, 0, 0, width, height)
            { Format = picture.Format };
        var playback = canvas with { Pixels = layers[1].Pixels };
        var top = overlay with { Pixels = pixels };
        layers = [canvas, top];
        Render(reference[0]);
        layers = [background, playback, canvas, top];
        start = GpuVideoStatistics.Capture();
        Render(actual);
        end = GpuVideoStatistics.Capture();
        if (!actual.AsSpan().SequenceEqual(reference[0]) || end.FrameUploads - start.FrameUploads != 2 ||
            end.GpuCopies != start.GpuCopies || end.PlaybackReuploads != start.PlaybackReuploads ||
            end.FrameReadbacks - start.FrameReadbacks != 1)
            throw new InvalidDataException("Hidden Vulkan inputs were transferred or changed the output.");

        // The selected picture index must address the trimmed scene in the recursive dispatch.
        layers = [playback];
        Render(reference[0]);
        layers = [background, canvas, playback];
        start = GpuVideoStatistics.Capture();
        Render(actual);
        end = GpuVideoStatistics.Capture();
        if (!actual.AsSpan().SequenceEqual(reference[0]) || end.FrameUploads != start.FrameUploads ||
            end.GpuCopies != start.GpuCopies || end.FrameReadbacks - start.FrameReadbacks != 1)
            throw new InvalidDataException("The opaque Vulkan picture was not bound directly.");
        Console.WriteLine($"PASS: {picture.Format} hidden layers skipped and visible Vulkan picture bound directly.");
    }
}
