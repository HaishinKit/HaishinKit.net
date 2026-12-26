using HaishinKit.Codecs;
using HaishinKit.Codecs.VulkanVideo;
using HaishinKit.Streaming;
using System.Runtime.InteropServices;
using HaishinKit.Mixer;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Mixer.Video;
using static HaishinKit.Mixer.Graphics.VideoCompositorMode;

#if HAISHINKIT_VULKAN
if (args is ["--check-av1-transfer", var bridge])
{
    VulkanCleanupCheck.CheckAv1(bridge);
    return;
}
#endif

if (args is ["--vulkan-encode", var format])
{
    var codec = format switch
    {
        "h264" => VideoStreamCodec.H264AnnexB,
        "hevc" or "hevc-hlg" => VideoStreamCodec.HevcAnnexB,
        _ => throw new ArgumentException("Expected h264, hevc or hevc-hlg.")
    };
    const int width = 1280, height = 720;
    const long duration = TimeSpan.TicksPerSecond / 30;
    var factory = new VulkanVideoEncoderFactory(inputBt601: true);
    using var hdr = format == "hevc-hlg" ? new HlgVideoOutput(width, height, codec, Vulkan, "vulkan") : null;
    var settings = new VideoEncoderSettings(width, height, 30, 2000000);
    using var encoder = hdr?.Registry.CreateEncoder(codec, settings) ?? factory.Create(codec, settings);
    var direct = (IGpuVideoEncoder)encoder;
    using var sdr = hdr == null ? new VideoCompositor(Vulkan) : null;
    var gpu = hdr?.Compositor ?? sdr!;
    for (int i = 0; i < 30; i++)
    {
        if (i == 15) encoder.SetTargetBitrate(1800000);
        if (i == 20) encoder.RequestKeyFrame();
        byte y = (byte)(40 + 5 * i);
        var layer = new VideoLayer(new byte[] { y, y, y, y, 90, 173 }, 2, 2, 0, 0, width, height);
        using var frame = gpu.TryComposeVulkanFrame(width, height, [layer]) ?? throw new IOException("No Vulkan frame.");
        Require(frame.Format == (hdr == null ? VideoLayerFormat.Nv12Bt601 : VideoLayerFormat.P010HlgBt2020),
            "Unexpected Vulkan input format.");
        Require(direct.CanEncode(frame), "Vulkan input import failed. Check the driver, bridge and adapter selection.");
        if (i == 29)
        {
            // Simulate failure of the next canvas dispatch after the queue accepted this picture.
            const System.Reflection.BindingFlags fields = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            var owner = frame.GetType().GetField("Owner", fields)!.GetValue(frame)!;
            owner.GetType().GetField("failed", fields)!.SetValue(owner, true);
            Require(!direct.CanEncode(frame), "A failed compositor still advertised direct input.");
        }
        var packet = direct.EncodeGpu(frame, i * duration, duration).Single();
        Require(packet.Timestamp == i * duration && packet.DecodeTimestamp == packet.Timestamp &&
            packet.Data.Length > 0 && (i is not (0 or 15 or 20) || packet.IsKeyFrame == true), "Unexpected access unit.");
    }
    Require(encoder.Drain().Count == 0, "Unexpected delayed packet.");
    Console.WriteLine($"PASS: Vulkan buffer to {codec}, 30 frames, bitrate reset, keyframe request and queued readback");
    return;
}

#if WINDOWS
if (args is ["--dxgi"])
{
    const int width = 1280, height = 720;
    const long duration = TimeSpan.TicksPerSecond / 30;
    using var runtime = new HaishinKit.Interop.MediaFoundation.MediaFoundationRuntime();
    using var device = new DxgiVideoDevice();
    using var other = new DxgiVideoDevice();
    using var compositor = new VulkanDxgiVideoCompositor(device);
    using var encoder = new HaishinKit.Codecs.MediaFoundation.MediaFoundationDxgiVideoCodec(device);
    Reject<OperationCanceledException>(() => compositor.ComposeSurface(width, height, [], 0,
        static (_, _) => throw new OperationCanceledException()));
    int packets = 0;
    for (int i = 0; i < 30; i++)
    {
        compositor.ComposeSurface(width, height, [], i * duration, (pts, frame) =>
        {
            Require(frame.Storage == VideoSurfaceStorage.DxgiTexture && !frame.IsHostReadable &&
                !frame.TryCopyTo(Span<byte>.Empty) && frame.IsOnDevice(device) && !frame.IsOnDevice(other),
                "Invalid DXGI device ownership or mapping.");
            packets += encoder.EncodeSurface(frame, pts, duration).Count;
        });
    }
    packets += encoder.Drain().Count;
    Require(packets > 0, "No hardware H.264 packets after drain.");
    Console.WriteLine($"PASS: {compositor.DeviceName} Vulkan to DXGI, device identity, failed consumer recovery and H.264 output");
    return;
}
#endif

VideoCompositorMode? expectedAuto = args switch
{
    [] => null,
    ["--expect-cpu"] or ["--expect-missing-loader"] or ["--expect-missing-symbol"] => Cpu,
    ["--expect-vulkan"] => Vulkan,
    _ => throw new ArgumentException("Expected --expect-cpu, --expect-missing-loader, --expect-missing-symbol or --expect-vulkan.")
};

Reject<ArgumentOutOfRangeException>(() => new VideoCompositor((VideoCompositorMode)99));
#if HAISHINKIT_VULKAN
VulkanCleanupCheck.Run();
#endif
CheckSurfaceDelivery();
CheckHlgQueue();
foreach (bool hlg in new[] { false, true })
{
    using (var cpu = Create(Cpu)) Check(hlg, cpu, Cpu, Cpu);

    VideoCompositorMode selected;
    using (var automatic = hlg ? VideoCompositor.CreateHlg() : new VideoCompositor())
    {
        selected = automatic.ActiveMode;
        if (expectedAuto.HasValue)
            Require(selected == expectedAuto, $"Expected {expectedAuto}, got {selected}: {automatic.FallbackReason}");
        if (args is ["--expect-missing-loader"])
            Require(automatic.FallbackDiagnostic is { Stage: GpuVideoStage.Initialization,
                Reason: GpuVideoFailure.LibraryMissing, Error: FileNotFoundException or DllNotFoundException },
                $"Expected a missing Vulkan loader, got {automatic.FallbackDiagnostic}");
        if (args is ["--expect-missing-symbol"])
            Require(automatic.FallbackDiagnostic?.Reason == GpuVideoFailure.LibraryMissing &&
                automatic.FallbackReason?.Contains("vk", StringComparison.OrdinalIgnoreCase) == true,
                $"Expected a missing Vulkan symbol, got {automatic.FallbackReason}");
        Check(hlg, automatic, Auto, selected);
    }

    if (selected == Vulkan)
    {
        if (!hlg) CheckOwnedFrames();
        using var gpu = Create(Vulkan);
        Check(hlg, gpu, Vulkan, Vulkan);
    }
    else
    {
        // A required GPU must never silently fall back if no driver or Vulkan build is available.
        Reject<NotSupportedException>(() => { using var unexpected = Create(Vulkan); });
        Console.WriteLine("PASS: required Vulkan rejected when unavailable");
    }

    VideoCompositor Create(VideoCompositorMode mode) =>
        hlg ? VideoCompositor.CreateHlg(mode) : new VideoCompositor(mode);
}

static void Require(bool ok, string error)
{
    if (!ok) throw new InvalidDataException(error);
}

static void Reject<T>(Action action) where T : Exception
{
    try { action(); }
    catch (T) { return; }
    throw new InvalidDataException($"Expected {typeof(T).Name}");
}

static void CheckOwnedFrames()
{
    const int w = 64, h = 36;
    using var cpu = new VideoCompositor(Cpu);
    using var hdr = VideoCompositor.CreateHlg(Vulkan);
    Require(cpu.TryComposeVulkanFrame(w, h, []) == null, "CPU compositor returned a Vulkan frame.");
    using var black = hdr.TryComposeVulkanFrame(w, h, []) ?? throw new IOException("No owned P010 frame.");
    var p010 = new byte[w * h * 3];
    var reference = new byte[p010.Length];
    hdr.ComposeHlg(w, h, [], reference);
    Require(black.Format == VideoLayerFormat.P010HlgBt2020 && black.TryCopyTo(p010) &&
        p010.AsSpan().SequenceEqual(reference), "Owned P010 picture differs from packed HLG.");
    var layer = new VideoLayer(new byte[] { 84, 84, 84, 84, 108, 151 }, 2, 2, 0, 0, w, h);
    using var canvas = new VideoCompositor(Vulkan);
    using var first = canvas.TryComposeVulkanFrame(w, h, [layer]) ?? throw new IOException("No owned Vulkan frame.");
    using var retained = first.Retain();
    first.Dispose();
    using var b = canvas.TryComposeVulkanFrame(w, h, []);
    using var c = canvas.TryComposeVulkanFrame(w, h, []);
    using var d = canvas.TryComposeVulkanFrame(w, h, []);
    Require(b != null && c != null && d != null && canvas.TryComposeVulkanFrame(w, h, []) == null,
        "The output frame queue did not bound retained images.");
    b!.Dispose();
    using var next = canvas.TryComposeVulkanFrame(w, h, []);
    Require(next != null, "Vulkan frame reuse failed.");
    canvas.Dispose();
    var actual = new byte[w * h * 3 / 2];
    var expected = new byte[actual.Length];
    cpu.Compose(w, h, [layer], expected);
    Require(retained.Storage == VideoSurfaceStorage.VulkanBuffer && !retained.TryCopyTo(actual.AsSpan(1)) &&
        retained.TryCopyTo(actual) && actual.AsSpan().SequenceEqual(expected), "Vulkan picture changed after reuse or shutdown.");
    Console.WriteLine("PASS: bounded Vulkan output, host fallback and delayed readback after disposal");
}

static void Check(bool hlg, VideoCompositor compositor, VideoCompositorMode requested, VideoCompositorMode initial)
{
    const int width = 64, height = 36;
    var mixer = hlg ? null : new MediaMixer(width, height, compositor);
    var actual = new byte[hlg ? width * height * 3 : mixer!.VideoFrameBytes];
    var expected = new byte[actual.Length];
    var background = new VideoLayer(new byte[] { 126, 126, 126, 126, 128, 128 }, 2, 2, 0, 0, width, height);
    if (hlg)
    {
        ushort[] peak = [940 << 6, 940 << 6, 940 << 6, 940 << 6, 512 << 6, 512 << 6];
        background = background with { Pixels = MemoryMarshal.AsBytes(peak.AsSpan()).ToArray(), Format = VideoLayerFormat.P010HlgBt2020 };
    }
    var overlay = new VideoLayer(new byte[] { 81, 81, 81, 81, 90, 240 }, 2, 2, 4, 4, 16, 16, 128);
    Require(compositor.Mode == requested && compositor.LastCompositionTime == TimeSpan.Zero, "Invalid initial state");
    Compare([background, overlay], initial);
    if (hlg)
    {
        // With a one-code mask, fractional corner coverage must round to
        // zero before applying opacity, or HLG amplifies a nearly black edge.
        Compare([background with { Alpha = new byte[] { 1, 1, 1, 1 },
            DrawWidth = 8, DrawHeight = 8, CornerRadius = 4 }], initial);
    }
    int calls = 0;
    Reject<InvalidOperationException>(() => compositor.ComposeSurface(width, height, [], actual, 0, (_, frame) =>
    {
        calls++;
        Reject<InvalidOperationException>(() => Render([]));
        throw new InvalidOperationException("Consumer failed.");
    }));
    Require(calls == 1 && compositor.ActiveMode == initial, "Consumer failure retried or disabled Vulkan.");
    string backend = compositor.DeviceName is { } name ? $"Vulkan ({name})" : "CPU";

    // Invalid input must propagate without disabling the GPU.
    if (hlg)
    {
        Reject<InvalidOperationException>(() => compositor.Compose(width, height, [], actual));
        Reject<ArgumentException>(() => compositor.ComposeHlg(width, height, [], new byte[1]));
    }
    else
    {
        Reject<InvalidOperationException>(() => compositor.ComposeHlg(width, height, [], actual));
        Reject<ArgumentException>(() => compositor.Compose(width, height, [], new byte[1]));
    }
    Reject<ArgumentException>(() => Render([overlay with { DrawWidth = 3 }]));
    Reject<ArgumentException>(() => Render([overlay with { Pixels = new byte[1] }]));
    Compare([background], initial);

    if (requested == Vulkan) VulkanUploadCheck.Run(compositor, hlg);

    // This CPU-compatible layer exceeds the Vulkan dimension limit. Check the failed frame
    // itself and a subsequent GPU-compatible scene to verify the fallback persists.
    var oversized = overlay with { DrawWidth = 8194 };
    if (requested == Vulkan)
    {
        Reject<ArgumentException>(() => Render([oversized]));
        var canvas = new VideoLayer(new byte[actual.Length], width, height, 0, 0, width, height) { Format = background.Format };
        Reject<ArgumentException>(() => Render([oversized, canvas]));
        Reject<ArgumentException>(() => Render([overlay with { Pixels = new byte[1] }, canvas]));
        Reject<ArgumentException>(() => Render([canvas with { Pixels = actual }, canvas]));
        Compare([background, canvas with { Opacity = 128 }], Vulkan);
        Compare([background, canvas with { CornerRadius = 8 }], Vulkan);
        Compare([background, canvas with { Alpha = new byte[width * height] }], Vulkan);
        Require(compositor.ActiveMode == Vulkan, "Required Vulkan silently switched to CPU");
    }
    else
    {
        Compare([background, oversized], Cpu);
        Compare([overlay], Cpu);
    }
    compositor.ComposeSurface(width, height, [background], actual, compositor, (owner, surface) =>
    {
        byte first = surface.Pixels[0];
        Task.Run(owner.Dispose).WaitAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
        Require(surface.Pixels[0] == first, "Disposal invalidated a borrowed surface.");
    });
    compositor.Dispose();
    Reject<ObjectDisposedException>(() => Render([]));
    if (requested == Auto && initial == Vulkan) backend += " -> CPU on oversized layer";
    Console.WriteLine($"PASS: {(hlg ? "P010" : "NV12")} {requested} -> {backend}");

    void Render(VideoLayer[] layers)
    {
        if (hlg) compositor.ComposeHlg(width, height, layers, actual);
        else mixer!.MixVideo(layers, actual);
    }

    void Compare(VideoLayer[] layers, VideoCompositorMode active)
    {
        if (hlg) P010HlgCompositor.Compose(width, height, layers, expected);
        else new Nv12Compositor().Compose(width, height, layers, expected);
        Array.Fill(actual, (byte)0xCD);
        byte[] copy = new byte[actual.Length];
        long cpuFrames = GpuVideoStatistics.Capture().AutomaticCpuFrames;
        compositor.ComposeSurface(width, height, layers, actual, copy, (target, surface) =>
        {
            Require(surface.Width == width && surface.Height == height &&
                surface.Format == (hlg ? VideoLayerFormat.P010HlgBt2020 : VideoLayerFormat.Nv12Bt601) &&
                surface.Storage == (active == Vulkan ? VideoSurfaceStorage.VulkanMapped : VideoSurfaceStorage.Cpu),
                "Wrong dimensions, format or memory type.");
            long readbacks = GpuVideoStatistics.Capture().FrameReadbacks;
            Require(surface.IsHostReadable && surface.Pixels.Length == target.Length &&
                !surface.TryCopyTo(target.AsSpan(1)) && surface.TryCopyTo(target), "Invalid surface copy.");
            Require(GpuVideoStatistics.Capture().FrameReadbacks - readbacks == (active == Vulkan ? 1 : 0),
                "Only a successful copy from a Vulkan mapping is a readback.");
        });
        if (active == Vulkan)
            Require(!actual.AsSpan().ContainsAnyExcept((byte)0xCD), "Mapped output overwrote the CPU fallback.");
        Render(layers);
        long expectedFallbacks = requested == Auto && active == Cpu ? 2 : 0;
        Require(GpuVideoStatistics.Capture().AutomaticCpuFrames - cpuFrames == expectedFallbacks,
            $"Unexpected automatic CPU count for surface and packed composition ({requested} -> {active}).");
        Require(actual.AsSpan().SequenceEqual(copy), "Surface and copy output disagree.");
        Require(compositor.Mode == requested && compositor.ActiveMode == active, $"Expected {requested} -> {active}");
        Require((active == Vulkan) == !string.IsNullOrWhiteSpace(compositor.DeviceName), "Inconsistent GPU identity");
        Require((requested == Auto && active == Cpu) == !string.IsNullOrWhiteSpace(compositor.FallbackReason) &&
            compositor.FallbackDiagnostic?.Message == compositor.FallbackReason &&
            compositor.FallbackDiagnostic?.Stage is null or GpuVideoStage.Initialization or GpuVideoStage.Composition,
            "Inconsistent fallback reason");
        Require(compositor.LastCompositionTime > TimeSpan.Zero, "No composition timing");
        if (hlg && active == Vulkan)
        {
            // The CPU uses lookup tables and the shader uses floating point transfer functions.
            var a = MemoryMarshal.Cast<byte, ushort>(actual);
            var b = MemoryMarshal.Cast<byte, ushort>(expected);
            for (int i = 0; i < a.Length; i++)
                Require((a[i] & 63) == 0 && Math.Abs(a[i] - b[i]) <= 64, "P010 differs by more than one code");
        }
        else Require(actual.AsSpan().SequenceEqual(expected), "Mismatch with CPU reference");
    }
}

static void CheckSurfaceDelivery()
{
    using var cpu = new VideoCompositor(Cpu);
    var sink = new SurfaceSink();
    foreach (IVideoCompositor backend in new IVideoCompositor[] { cpu, new Nv12Compositor() })
    {
        var mixer = new MediaMixer(16, 16, backend);
        mixer.RegisterOutput(sink);
        var scratch = new byte[mixer.VideoFrameBytes];
        Action<SurfaceSink, VideoSurface> check = static (output, surface) =>
        {
            if (surface.Storage != VideoSurfaceStorage.Cpu || !output.Copy.AsSpan().SequenceEqual(surface.Pixels))
                throw new InvalidDataException("Registered mixer output and surface disagree.");
        };
        for (int i = 0; i < 64; i++) mixer.MixVideoSurface([], scratch, TimeSpan.Zero, sink, check);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1024; i++) mixer.MixVideoSurface([], scratch, TimeSpan.Zero, sink, check);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Require(allocated == 0 && sink.Calls == 1088, $"Unexpected callback count or allocations: {sink.Calls}, {allocated} B");
        sink.Calls = 0;
    }
    Console.WriteLine("PASS: timed surface delivery and CPU fallback, 0 B / 1024 frames");
}

static void CheckHlgQueue()
{
    using var hlg = new HlgVideoOutput(16, 16, Cpu);
    using var queue = new MediaSendQueue(16, 16);
    using var timeout = new CancellationTokenSource();
    var sink = new SurfaceSink { Copy = new byte[16 * 16 * 3] };
    var pixels = new byte[16 * 16 * 3 / 2];
    pixels.AsSpan().Fill(128);
    VideoLayer[] layers = [new(pixels, 16, 16, 0, 0, 16, 16)];
    queue.VideoHlg(TimeSpan.Zero, layers);
    queue.Video(TimeSpan.FromSeconds(1), pixels);
    queue.Drain();
    queue.SendHlg(sink, new TaskCompletionSource().Task, new(48000, 2), timeout, TimeSpan.FromSeconds(5), _ => { }, hlg);
    Require(sink.Calls == 2 && sink.Copy.AsSpan().SequenceEqual(hlg.Compose(layers)), "Queued HLG surface mismatch.");
    Console.WriteLine("PASS: queued P010 surface delivery from SDR and scene inputs");
}

sealed class SurfaceSink : IFormattedMediaMixerOutput
{
    public byte[] Copy = new byte[16 * 16 * 3 / 2];
    public int Calls;
    public void OnVideo(TimeSpan time, ReadOnlySpan<byte> pixels, int width, int height)
    {
        if (width != 16 || height != 16 || pixels.Length != Copy.Length)
            throw new InvalidDataException("Wrong output dimensions.");
        pixels.CopyTo(Copy);
        Calls++;
    }
    public void OnAudio(TimeSpan time, ReadOnlySpan<short> pcm, HaishinKit.Mixer.Audio.MixerAudioFormat format) =>
        throw new InvalidOperationException();
}
