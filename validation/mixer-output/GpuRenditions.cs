using System.Diagnostics;
using System.Reflection;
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
    private sealed class Unsupported(byte[] bytes, int width = 166, int height = 102)
        : GpuVideoFrame(width, height, VideoLayerFormat.Nv12Bt601, VideoSurfaceStorage.VulkanBuffer)
    {
        public int Reads;
        public bool Unreadable;
        public override GpuVideoFrame Retain() => new Unsupported(bytes, Width, Height);
        public override void Dispose() { }
        public override bool TryCopyTo(Span<byte> destination) { Reads++; return !Unreadable && bytes.AsSpan().TryCopyTo(destination); }
    }

    public static void Fallback()
    {
        var data = new byte[166 * 102 * 3 / 2];
        new Random(791).NextBytes(data);
        CheckReadback(data);
        using var frame = new Unsupported(data);
        CheckOutput(frame, data, scaled: false);
        if (frame.Reads != 1) throw new InvalidOperationException("Expected one CPU fallback readback.");
        Console.WriteLine("PASS GPU primary with CPU rendition fallback and one source readback.");
        CheckIsolation(frame);
        CheckDiagnostics();
        CheckRenditionBuffers();
    }

    // Force failure between the two scale operations without relying on a native driver fault.
    private static void CheckRenditionBuffers()
    {
        var mixer = new MediaMixer(3840, 2160);
        var videos = new VideoCodecRegistry();
        var factory = new TestVideoFactory();
        videos.RegisterEncoder(factory);
        var audio = new AudioCodecRegistry();
        audio.RegisterEncoder(new TestAudioFactory());
        var settings = new MediaMixerEncoding
        {
            VideoRenditions = [new(7, 500_000), new(23, 180_000)],
            VideoInputs = [new(9, 960, 540, 200_000)],
            TrackFailurePolicy = AdditionalTrackFailurePolicy.DisableFailedTrack
        };
        var bytes = new byte[1920 * 1080 * 3 / 2];
        using var half = new Unsupported(bytes, 1920, 1080);
        using var quarter = new Unsupported([], 960, 540);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        long before = GC.GetAllocatedBytesForCurrentThread();
        using var output = MediaMixerOutput.StartPublishing(mixer, () => new CaptureSession(), settings, default, videos, audio);
        var encode = typeof(MediaMixerOutput).GetMethod("EncodeScaledRendition", flags)!
            .CreateDelegate<Func<int, GpuVideoFrame, long, ReadOnlySpan<byte>>>(output);
        var fallback = typeof(MediaMixerOutput).GetMethod("ScalingSource", flags)!
            .CreateDelegate<Func<int, int, GpuVideoFrame, ReadOnlySpan<byte>, GpuVideoDiagnostic?, ReadOnlySpan<byte>>>(output);
        foreach (var encoder in factory.Created) encoder.SuppressPackets = encoder.AcceptGpu = true;
        var encoderHalf = factory.Created[1];
        if (!encode(0, half, 0).IsEmpty || !encode(1, quarter, 0).IsEmpty || half.Reads != 0 || quarter.Reads != 0 ||
            encoderHalf.GpuFrames != 1 || factory.Created[2].GpuFrames != 1)
            throw new InvalidDataException("Direct renditions requested packed input.");
        long startup = GC.GetAllocatedBytesForCurrentThread() - before;
        if (startup >= quarter.ByteCount)
            throw new InvalidDataException($"Direct output allocated at least one full rendition ({startup} B).");
        if (output.AcceptsVideoTrack(7) || output.AcceptsVideoTrack(23) || !output.AcceptsVideoTrack(9))
            throw new InvalidDataException("An unallocated rendition was mistaken for an independent input.");
        try
        {
            output.OnVideoTrack(23, default, bytes.AsSpan(0, quarter.ByteCount), 960, 540);
            throw new InvalidDataException("A rendition accepted an independent input.");
        }
        catch (ArgumentException) { }

        encoderHalf.AcceptGpu = false;
        bytes.AsSpan().Fill(61);
        var packed = encode(0, half, 1);
        half.Unreadable = true;
        if (!packed.SequenceEqual(bytes) || !fallback(1, 2, half, packed, null).SequenceEqual(bytes) || half.Reads != 1 ||
            output.GetVideoTrackDiagnostics(7)?.LastGpuReadbackDiagnostic?.Reason != GpuVideoFailure.EncoderRejectedFrame ||
            output.GetVideoTrackDiagnostics(23)?.LastGpuReadbackDiagnostic?.Stage != GpuVideoStage.Scaling)
            throw new InvalidDataException("Failed GPU scaling did not reuse the preceding host encoder's readback.");

        half.Unreadable = false;
        bytes.AsSpan().Fill(92);
        encoderHalf.AcceptGpu = true;
        before = GC.GetAllocatedBytesForCurrentThread();
        var direct = encode(0, half, 2);
        if (!direct.IsEmpty || !fallback(1, 2, half, direct, null).SequenceEqual(bytes) || half.Reads != 2 ||
            GC.GetAllocatedBytesForCurrentThread() != before)
            throw new InvalidDataException("Fallback after direct input used stale pixels or allocated another buffer.");

        half.Unreadable = true;
        encoderHalf.AcceptGpu = false;
        if (!encode(0, half, 3).IsEmpty || half.Reads != 3 || !encode(0, half, 4).IsEmpty || half.Reads != 3)
            throw new InvalidDataException("Failed or disabled renditions exposed stale pixels.");
        Console.WriteLine($"PASS 4K direct rendition setup and submission ({startup} B), one readback across encoder and scaling fallback, no stale pixels.");
    }

    private static void CheckReadback(byte[] data)
    {
        using var frame = new Unsupported(data);
        using var wrong = new Unsupported(data, frame.Width - 2);
        var mixer = new MediaMixer(frame.Width, frame.Height);
        var audio = new AudioCodecRegistry();
        audio.RegisterEncoder(new TestAudioFactory());
        MediaMixerOutput Open(TestVideoFactory factory)
        {
            var videos = new VideoCodecRegistry();
            videos.RegisterEncoder(factory);
            return MediaMixerOutput.StartPublishing(mixer, () => new CaptureSession(), new(), default, videos, audio);
        }
        var factory = new TestVideoFactory();
        using var output = Open(factory);
        using var packed = Open(new(packedOnly: true));
        if (output.LastGpuReadbackDiagnostic != null ||
            output.SubmitGpuVideo(default, wrong) != GpuVideoSubmission.Readback ||
            output.GetVideoTrackDiagnostics(0)?.LastGpuReadbackDiagnostic != output.LastGpuReadbackDiagnostic ||
            output.LastGpuReadbackDiagnostic?.Reason != GpuVideoFailure.OutputSizeMismatch || factory.Last.Checks != 0)
            throw new InvalidDataException("Size mismatch probed the encoder or lost the readback reason.");

        using var preview = new VideoPreviewOutput();
        mixer.RegisterOutput(preview);
        long readbacks = GpuVideoStatistics.Capture().MixerOutputReadbacks;
        if (mixer.MixGpuVideo([new(frame, 0, 0, frame.Width, frame.Height)], new byte[data.Length], default, out var scene) != 1 ||
            scene != null || frame.Reads != 1 || GpuVideoStatistics.Capture().MixerOutputReadbacks != readbacks + 1 ||
            output.LastGpuReadbackDiagnostic is not { Stage: GpuVideoStage.Output, Reason: GpuVideoFailure.EncoderRejectedFrame } ||
            packed.LastGpuReadbackDiagnostic?.Reason != GpuVideoFailure.EncoderRequiresPixels || factory.Last.Checks != 1 ||
            !preview.TryTake(out var native, out _, out _) || native == null)
            throw new InvalidDataException("Independent output decisions or shared mixer readback lost.");
        native.Dispose();
        mixer.UnregisterOutput(preview);

        using var queue = new MediaSendQueue(frame.Width, frame.Height);
        using var timeout = new CancellationTokenSource();
        queue.VideoGpu(default, frame);
        queue.Video(TimeSpan.FromMilliseconds(33), data);
        queue.Drain();
        queue.Send(output, output.TransportCompletion, new(48000, 2), timeout, TimeSpan.FromSeconds(5), _ => { });
        if (queue.LastGpuReadbackDiagnostic?.Reason != GpuVideoFailure.EncoderRejectedFrame ||
            output.LastGpuReadbackDiagnostic != queue.LastGpuReadbackDiagnostic || factory.Last.Checks != 2)
            throw new InvalidDataException("Queued rejection was probed again or cleared by a host frame.");
        factory.Last.AcceptGpu = true;
        if (output.SubmitGpuVideo(TimeSpan.FromMilliseconds(66), frame) != GpuVideoSubmission.Accepted ||
            output.LastGpuReadbackDiagnostic != null || factory.Last.GpuFrames != 1 || frame.Reads != 1)
            throw new InvalidDataException("Accepted native input kept a stale readback reason.");
        factory.Last.AcceptGpu = false;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1024; i++) output.SubmitGpuVideo(default, frame);
        if (GC.GetAllocatedBytesForCurrentThread() != before || output.LastGpuReadbackDiagnostic == null)
            throw new InvalidDataException("Repeated encoder rejections allocated diagnostics or lost the decision.");
        output.Dispose();
        if (output.SubmitGpuVideo(default, frame) != GpuVideoSubmission.Skipped || output.LastGpuReadbackDiagnostic != null)
            throw new InvalidDataException("Skipped native input kept a stale readback reason.");
        Console.WriteLine("PASS GPU preview and two output-specific rejections, one shared readback, queue propagation and 0 B / 1024 rejections.");
    }

    private static void CheckDiagnostics()
    {
        var mixer = new MediaMixer(16, 16);
        var videos = new VideoCodecRegistry();
        var factory = new TestVideoFactory();
        videos.RegisterEncoder(factory);
        var audio = new AudioCodecRegistry();
        audio.RegisterEncoder(new TestAudioFactory());
        var settings = new MediaMixerEncoding
        {
            VideoRenditions = [new(255, 500_000), new(7, 180_000)],
            VideoInputs = [new(23, 8, 8, 200_000)],
            AudioChannelTracks = [new(255, 0, 64_000), new(1, 0, 64_000)]
        };
        using var output = MediaMixerOutput.StartPublishing(mixer, () => new CaptureSession(), settings, default, videos, audio);
        foreach (byte id in new byte[] { 0, 7, 23, 255 })
            if (output.GetVideoTrackDiagnostics(id) != new VideoTrackDiagnostics(id, null, null))
                throw new InvalidDataException("Expected one initial snapshot per video track using the registered factory.");
        if (output.GetVideoTrackDiagnostics(1) != null || output.GetVideoTrackDiagnostics(2) != null)
            throw new InvalidDataException("Audio-only and unknown IDs must not resolve to a video track.");
        foreach (var encoder in factory.Created) encoder.SuppressPackets = true;
        factory.Created[0].AcceptGpu = true;
        var pixels = new byte[mixer.VideoFrameBytes];
        using var frame = new Unsupported(pixels, 16, 16);
        VideoTrackDiagnostics? observed = null;
        factory.Created[1].OnEncode = () =>
            observed = Task.Run(() => output.GetVideoTrackDiagnostics(7)).GetAwaiter().GetResult();
        output.SubmitGpuVideo(default, frame);
        factory.Created[1].OnEncode = null;
        var reason = output.GetVideoTrackDiagnostics(255)?.LastGpuReadbackDiagnostic;
        if (reason is not { Stage: GpuVideoStage.Scaling, Reason: GpuVideoFailure.Unsupported } ||
            observed?.LastGpuReadbackDiagnostic != reason ||
            !ReferenceEquals(output.GetVideoTrackDiagnostics(7)?.LastGpuReadbackDiagnostic, reason) ||
            output.LastGpuReadbackDiagnostic != null || frame.Reads != 1)
            throw new InvalidDataException("Renditions should share the source readback and its scaling diagnostic.");

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1024; i++)
        {
            output.SubmitGpuVideo(TimeSpan.FromTicks(i + 1), frame);
            if (!ReferenceEquals(output.GetVideoTrackDiagnostics(7)?.LastGpuReadbackDiagnostic, reason))
                throw new InvalidDataException("Scaling fallback failed to reuse its diagnostic.");
        }
        if (GC.GetAllocatedBytesForCurrentThread() != before || frame.Reads != 1025)
            throw new InvalidDataException("Repeated scaling fallback or diagnostic reads allocated or repeated a copy.");
        ((IMediaMixerOutput)output).OnVideo(default, pixels, 16, 16);
        output.OnVideoTrack(23, default, pixels.AsSpan(0, 8 * 8 * 3 / 2), 8, 8);
        factory.Created[0].AcceptGpu = false;
        if (output.SubmitGpuVideo(default, frame) != GpuVideoSubmission.Readback ||
            output.GetVideoTrackDiagnostics(0)?.LastGpuReadbackDiagnostic?.Reason != GpuVideoFailure.EncoderRejectedFrame ||
            output.GetVideoTrackDiagnostics(255)?.LastGpuReadbackDiagnostic != reason ||
            output.GetVideoTrackDiagnostics(23) != new VideoTrackDiagnostics(23, null, null))
            throw new InvalidDataException("Packed input or the main encoder changed an unrelated track's decision.");
        output.Dispose();
        if (output.GetVideoTrackDiagnostics(7) != observed)
            throw new InvalidDataException("Final diagnostics changed after disposal.");
        Console.WriteLine("PASS per-track GPU decisions for sparse IDs, independent and packed inputs, 0 B / 1024 shared fallbacks.");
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
        long submissions = GpuVideoStatistics.Capture().EncoderSubmissions;
        if (output.SubmitGpuVideo(time, frame) != GpuVideoSubmission.Accepted ||
            factory.Created[0].GpuFrames != 1 || !half.AsSpan().SequenceEqual(factory.Created[1].Pixels) ||
            (scaled ? factory.Created[2].GpuFrames != 1 : !quarter.AsSpan().SequenceEqual(factory.Created[2].Pixels)) ||
            !capture.Video.Select(s => s.TrackId).SequenceEqual(new byte[] { 0, 7, 23 }) ||
            capture.Video.Any(s => s.PresentationTime != time))
            throw new InvalidOperationException("Mixed GPU/CPU routes lost a frame, pixels or timestamp.");
        if (GpuVideoStatistics.Capture().EncoderSubmissions - submissions != (scaled ? 2 : 1))
            throw new InvalidOperationException("GPU submission count disagrees with the primary and rendition inputs.");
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
        CheckScaledDecisions(input);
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
        CheckScaledDecisions(source);
        Hardware("video-toolbox", source);
    }
#endif

    private static void CheckScaledDecisions(GpuVideoFrame source)
    {
        var mixer = new MediaMixer(source.Width, source.Height);
        var videos = new VideoCodecRegistry();
        var factory = new TestVideoFactory(packedWidth: source.Width / 4 & ~1);
        videos.RegisterEncoder(factory);
        var audio = new AudioCodecRegistry();
        audio.RegisterEncoder(new TestAudioFactory());
        var settings = new MediaMixerEncoding
        {
            VideoRenditions = [new(7, 500_000), new(23, 180_000)],
            TrackFailurePolicy = AdditionalTrackFailurePolicy.DisableFailedTrack
        };
        using var output = MediaMixerOutput.StartPublishing(mixer, () => new CaptureSession(), settings, default, videos, audio);
        factory.Created[0].AcceptGpu = true;
        var half = factory.Created[1];
        using var queue = new MediaSendQueue(source.Width, source.Height);
        using var timeout = new CancellationTokenSource();
        queue.VideoGpu(default, source);
        queue.Drain();
        queue.Send(output, output.TransportCompletion, new(48000, 2), timeout, TimeSpan.FromSeconds(5), _ => { });
        if (queue.LastGpuReadbackDiagnostic != null || output.LastGpuReadbackDiagnostic != null || half.Checks != 1 ||
            output.GetVideoTrackDiagnostics(7)?.LastGpuReadbackDiagnostic is not
                { Stage: GpuVideoStage.Output, Reason: GpuVideoFailure.EncoderRejectedFrame } ||
            output.GetVideoTrackDiagnostics(23)?.LastGpuReadbackDiagnostic?.Reason != GpuVideoFailure.EncoderRequiresPixels)
            throw new InvalidDataException("Per-encoder readback decisions were lost or leaked into the main handoff.");
        half.AcceptGpu = true;
        output.SubmitGpuVideo(TimeSpan.FromMilliseconds(40), source);
        if (half.GpuFrames != 1 || output.GetVideoTrackDiagnostics(7)?.LastGpuReadbackDiagnostic != null)
            throw new InvalidDataException("An accepted rendition retained a stale rejection.");
        half.AcceptGpu = false;
        half.OnEncode = () => throw new IOException();
        output.SubmitGpuVideo(TimeSpan.FromMilliseconds(80), source);
        using var broken = new Unsupported([], source.Width, source.Height) { Unreadable = true };
        output.SubmitGpuVideo(TimeSpan.FromMilliseconds(120), broken);
        if (broken.Reads != 1 || output.GetTrackStatistics() is not
            [{ Units: 4 }, { Failure: "IOException" }, { Units: 3, Failure: "IOException" }, _] ||
            output.GetVideoTrackDiagnostics(7)?.LastGpuReadbackDiagnostic?.Reason != GpuVideoFailure.EncoderRejectedFrame ||
            output.GetVideoTrackDiagnostics(23)?.LastGpuReadbackDiagnostic?.Stage != GpuVideoStage.Scaling)
            throw new InvalidDataException("Failed readback lost the active decision or overwrote a disabled track.");
        Console.WriteLine("PASS scaled GPU rejection, packed-only encoder, recovery, failed copy and disabled track diagnostics.");
    }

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
            var before = GpuVideoStatistics.Capture();
            using var incompatible = new Unsupported(new byte[source.ByteCount], source.Width, source.Height);
            if (output.SubmitGpuVideo(default, incompatible) != GpuVideoSubmission.Readback || incompatible.Reads != 0 ||
                output.LastGpuReadbackDiagnostic?.Reason != GpuVideoFailure.EncoderRejectedFrame)
                throw new InvalidOperationException("Unexpected handling of an incompatible GPU image.");
            for (int i = 0; i < count; i++)
                if (output.SubmitGpuVideo(TimeSpan.FromTicks(i * TimeSpan.TicksPerSecond / 30), source)
                    != GpuVideoSubmission.Accepted || output.LastGpuReadbackDiagnostic != null)
                    throw new InvalidOperationException("Primary GPU frame rejected or stale readback reason.");
            var tracks = output.GetTrackStatistics().Where(track => track.IsVideo).ToArray();
            if (tracks.Length != 3 || tracks.Any(t => t.GpuInputs != count || t.Dropped != 0 || t.Failure != null ||
                output.GetVideoTrackDiagnostics(t.TrackId) != new VideoTrackDiagnostics(t.TrackId, null, null)))
                throw new InvalidOperationException("A rendition lost direct GPU input.");
            var after = GpuVideoStatistics.Capture();
            if (after.EncoderSubmissions - before.EncoderSubmissions != count * tracks.Length ||
                after.FrameReadbacks != before.FrameReadbacks)
                throw new InvalidOperationException("Expected direct GPU submission on each video track without readback.");
        }
        foreach (byte id in new byte[] { 0, 7, 23 })
            if (capture.Video.Count(packet => packet.TrackId == id) != count)
                throw new InvalidOperationException($"Unexpected packet count on track {id}.");
        Console.WriteLine($"PASS {backend} H264 direct input, 1280x768 -> 640x384 -> 320x192, 8 frames per track.");
    }
}
