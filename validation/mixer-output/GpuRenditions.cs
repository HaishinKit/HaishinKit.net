using System.Diagnostics;
using HaishinKit.Codecs;
using HaishinKit.Mixer;
using HaishinKit.Mixer.Audio;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Mixer.Video;

static class GpuRenditions
{
    private static GpuVideoFrame Half(GpuVideoScaler scaler, GpuVideoFrame frame) =>
        scaler.TryScale(frame, (frame.Width / 2) & ~1, (frame.Height / 2) & ~1)
        ?? throw new InvalidOperationException("GPU downsample failed.");

    private static byte[] Read(GpuVideoFrame frame)
    {
        var data = new byte[frame.ByteCount];
        if (!frame.TryCopyTo(data)) throw new InvalidDataException("Readback failed.");
        return data;
    }

    private static byte[] Reference(byte[] data, int width, int height)
    {
        int w = (width / 2) & ~1, h = (height / 2) & ~1;
        var result = new byte[w * h * 3 / 2];
        for (int i = 0; i < result.Length; i++)
        {
            bool uv = i >= w * h;
            int step = uv ? 2 : 1;
            int x = i % w, y = i / w - (uv ? h : 0);
            int pos = ((uv ? height : 0) + y * 2) * width + (x / step * 2 * step) + x % step;
            result[i] = (byte)((data[pos] + data[pos + step] + data[pos + width] + data[pos + width + step] + 2) / 4);
        }
        return result;
    }

    // A valid GPU input to the primary encoder, without any SDK-native scaling support.
    private sealed class Unsupported(byte[] bytes) : GpuVideoFrame(166, 102, VideoLayerFormat.Nv12Bt601, VideoSurfaceStorage.VulkanBuffer)
    {
        public int Reads;
        public bool Unreadable;
        public override GpuVideoFrame Retain() => throw new InvalidOperationException();
        public override void Dispose() { }
        public override bool TryCopyTo(Span<byte> destination) { Reads++; return !Unreadable && bytes.AsSpan().TryCopyTo(destination); }
    }

    public static void Fallback()
    {
        var data = new byte[166 * 102 * 3 / 2];
        new Random(791).NextBytes(data);
        using var frame = new Unsupported(data);
        CheckOutput(frame, data, scaled: false);
        if (frame.Reads != 1) throw new InvalidOperationException("Expected one CPU fallback readback.");
        Console.WriteLine("PASS GPU primary with CPU rendition fallback and one source readback.");
        CheckIsolation(frame);
    }

    private static void CheckIsolation(Unsupported frame)
    {
        var mixer = new MediaMixer(frame.Width, frame.Height);
        var videos = new VideoCodecRegistry();
        var factory = new TestVideoFactory();
        videos.RegisterEncoder(factory);
        var audio = new AudioCodecRegistry();
        audio.RegisterEncoder(new TestAudioFactory());
        var settings = new MediaMixerEncoding
        {
            VideoRenditions = [new(1, 500_000), new(2, 180_000)],
            VideoInputs = [new(3, 80, 48, 200_000)],
            TrackFailurePolicy = AdditionalTrackFailurePolicy.DisableFailedTrack
        };
        using var output = MediaMixerOutput.StartPublishing(mixer, () => new CaptureSession(), settings, default, videos, audio);
        factory.Created[0].AcceptGpu = true;
        factory.Created[1].OnEncode = () => throw new IOException();
        output.SubmitGpuVideo(default, frame);
        if (output.GetTrackStatistics()[2].Units != 1) throw new IOException("Dependent layer lost after encoder failure.");
        frame.Unreadable = true;
        int before = frame.Reads;
        output.SubmitGpuVideo(TimeSpan.FromMilliseconds(40), frame);
        output.SubmitGpuVideo(TimeSpan.FromMilliseconds(80), frame);
        output.OnVideoTrack(3, default, new byte[80 * 48 * 3 / 2], 80, 48);
        if (frame.Reads != before + 1 || output.GetTrackStatistics() is not
            [{ Units: 3 }, { Failure: "IOException" }, { Failure: "IOException" }, { Units: 1 }, _])
            throw new IOException("A failed scaling source affected other tracks or was read again.");
        Console.WriteLine("PASS isolated GPU readback failure, retained primary and independent track.");
    }

    private static void CheckOutput(GpuVideoFrame frame, byte[] pixels, bool scaled)
    {
        var mixer = new MediaMixer(frame.Width, frame.Height, null, new MixerAudioFormat(48000, 2));
        var videos = new VideoCodecRegistry();
        var factory = new TestVideoFactory();
        videos.RegisterEncoder(factory);
        var audio = new AudioCodecRegistry();
        audio.RegisterEncoder(new TestAudioFactory());
        var capture = new CaptureSession();
        using var output = MediaMixerOutput.StartPublishing(mixer, () => capture,
            new MediaMixerEncoding { VideoRenditions = [new(7, 500_000), new(23, 180_000)] }, default, videos, audio);
        foreach (var encoder in factory.Created) encoder.CapturePixels = true;
        factory.Created[0].AcceptGpu = factory.Created[2].AcceptGpu = true;
        var time = TimeSpan.FromMilliseconds(100);
        var half = Reference(pixels, frame.Width, frame.Height);
        var quarter = Reference(half, frame.Width / 2 & ~1, frame.Height / 2 & ~1);
        if (output.SubmitGpuVideo(time, frame) != GpuVideoSubmission.Accepted ||
            factory.Created[0].GpuFrames != 1 || !half.AsSpan().SequenceEqual(factory.Created[1].Pixels) ||
            (scaled ? factory.Created[2].GpuFrames != 1 : !quarter.AsSpan().SequenceEqual(factory.Created[2].Pixels)) ||
            !capture.Video.Select(s => s.TrackId).SequenceEqual(new byte[] { 0, 7, 23 }) ||
            capture.Video.Any(s => s.PresentationTime != time))
            throw new InvalidOperationException("Mixed GPU/CPU routes lost a frame, pixels or timestamp.");
    }

    public static void Vulkan()
    {
        using var compositor = new VideoCompositor(VideoCompositorMode.Vulkan);
        using var scaler = new GpuVideoScaler();
        using var other = new GpuVideoScaler();
        foreach (var (w, h) in new[] { (4, 4), (14, 12), (166, 104), (332, 204), (1920, 1080) })
        {
            var pixels = new byte[w * h * 3 / 2];
            new Random(w).NextBytes(pixels);
            using var source = compositor.TryComposeVulkanFrame(w, h, [new(pixels, w, h, 0, 0, w, h)])
                ?? throw new InvalidOperationException("No Vulkan frame.");
            if (scaler.TryScale(source, w, h) != null) throw new InvalidOperationException("Invalid dimensions accepted.");
            using var second = source.Retain();
            using var half = Half(scaler, source);
            using var cached = Half(other, second);
            var buffer = half.GetType().GetField("Buffer", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            if (!ReferenceEquals(buffer.GetValue(half), buffer.GetValue(cached)))
                throw new InvalidDataException("Different outputs recomputed the same rendition.");
            source.Dispose();
            second.Dispose();
            var expected = Reference(pixels, w, h);
            if (!Read(half).SequenceEqual(expected) || !Read(cached).SequenceEqual(expected))
                throw new InvalidDataException($"Vulkan pixels differ at {w}x{h}.");
            if (half.Width < 4 || half.Height < 4) continue;
            using var quarter = Half(scaler, half);
            if (!Read(quarter).SequenceEqual(Reference(expected, half.Width, half.Height)))
                throw new InvalidDataException("Vulkan second level differs.");
        }
        Console.WriteLine($"PASS {compositor.DeviceName} Vulkan NV12 box filter, retained frames and reuse across outputs.");
        const int count = 30;
        long scale = 0, reuse = 0;
        for (int i = -3; i < count; i++)
        {
            using var source = compositor.TryComposeVulkanFrame(1920, 1080, [])!;
            using var retained = source.Retain();
            long start = Stopwatch.GetTimestamp();
            using var half = Half(scaler, source);
            using var quarter = Half(scaler, half);
            long middle = Stopwatch.GetTimestamp();
            using var sharedHalf = Half(other, retained);
            using var sharedQuarter = Half(other, sharedHalf);
            long end = Stopwatch.GetTimestamp();
            if (i < 0) continue;
            scale += middle - start;
            reuse += end - middle;
        }
        Console.WriteLine($"1080p -> 540p -> 270p ({count} frames), mean GPU {scale * 1000d / Stopwatch.Frequency / count:F3} ms, " +
            $"second output {reuse * 1e6 / Stopwatch.Frequency / count:F2} us, excluding composition and encoding.");
        const int width = 332, height = 204;
        var data = new byte[width * height * 3 / 2];
        new Random(611).NextBytes(data);
        using var input = compositor.TryComposeVulkanFrame(width, height, [new(data, width, height, 0, 0, width, height)])!;
        CheckOutput(input, data, scaled: true);
        Console.WriteLine("PASS direct primary and quarter-size GPU input with half-size CPU encoder.");
    }

    public static void VulkanVideo()
    {
        using var compositor = new VideoCompositor(VideoCompositorMode.Vulkan);
        using var source = compositor.TryComposeVulkanFrame(1280, 768, [])
            ?? throw new InvalidOperationException("No Vulkan frame.");
        Hardware("vulkan", source);
    }

#if !WINDOWS
    public static void Metal()
    {
        var pixels = new byte[1280 * 768 * 3 / 2];
        new Random(555).NextBytes(pixels);
        using var source = AppleVideoFrame.Upload(1280, 768, VideoLayerFormat.Nv12Bt601, pixels);
        Hardware("video-toolbox", source);
    }
#endif

    private static void Hardware(string backend, GpuVideoFrame source)
    {
        var audio = new AudioCodecRegistry();
        audio.RegisterEncoder(new TestAudioFactory());
        var capture = new CaptureSession();
        var settings = new MediaMixerEncoding { VideoRenditions = [new(7, 600_000), new(23, 200_000)] };
        var registry = CodecCapabilities.CreateHardwareRegistry(backend, settings.VideoCodec);
        var mixer = new MediaMixer(source.Width, source.Height);
        const int count = 8;
        using (var output = MediaMixerOutput.StartPublishing(mixer, () => capture, settings, default, registry, audio))
        {
            for (int i = 0; i < count; i++)
                if (output.SubmitGpuVideo(TimeSpan.FromTicks(i * TimeSpan.TicksPerSecond / 30), source)
                    != GpuVideoSubmission.Accepted) throw new InvalidOperationException("Primary GPU frame rejected.");
            var tracks = output.GetTrackStatistics().Where(track => track.IsVideo).ToArray();
            if (tracks.Length != 3 || tracks.Any(t => t.GpuInputs != count || t.Dropped != 0 || t.Failure != null))
                throw new InvalidOperationException("A rendition lost direct GPU input.");
        }
        foreach (byte id in new byte[] { 0, 7, 23 })
            if (capture.Video.Count(packet => packet.TrackId == id) != count)
                throw new InvalidOperationException($"Unexpected packet count on track {id}.");
        Console.WriteLine($"PASS {backend} H264 direct input, 1280x768 -> 640x384 -> 320x192, 8 frames per track.");
    }
}
