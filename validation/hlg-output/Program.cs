using System.Runtime.InteropServices;
using HaishinKit.Codecs;
using HaishinKit.Mixer;
using HaishinKit.Mixer.Audio;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Mixer.Video;
using HaishinKit.Streaming;

if (args is not ([] or ["--encode" or "--hevc" or "--video-toolbox" or "--vulkan" or "--media-foundation", _] or ["--missing"]))
    throw new ArgumentException("Expected --encode <output.obu>, --hevc <output.hevc>, --video-toolbox <output.hevc>, --vulkan <output.hevc>, --media-foundation <output.hevc>, --missing or no arguments.");

bool videoToolbox = args is ["--video-toolbox", _];
if (videoToolbox && !OperatingSystem.IsMacOS())
    throw new PlatformNotSupportedException("VideoToolbox is available on macOS only.");
bool vulkan = args is ["--vulkan", _];
string? selected = args is ["--media-foundation", _] ? "media-foundation" :
    vulkan ? "vulkan" : videoToolbox ? "video-toolbox" : null;
bool hevc = selected != null || args is ["--hevc", _] || (args is ["--missing"] && OperatingSystem.IsMacOS());
var codec = hevc ? VideoStreamCodec.HevcAnnexB : VideoStreamCodec.Av1;
int width = hevc ? 640 : 160, height = hevc ? 360 : 96, size = width * height;
var settings = new VideoEncoderSettings(width, height, 30, hevc ? 900000 : 400000);

void Reject(VideoStreamCodec invalid)
{
    if (CodecCapabilities.GetHlgVideoEncoderOptions(invalid) != null ||
        HlgVideoOutput.ProbeEncoder(invalid, settings).Status != CodecProbeStatus.Unsupported)
        throw new InvalidDataException($"Unexpected HLG support for {invalid}.");
    try { using var unsupported = new HlgVideoOutput(width, height, invalid, VideoCompositorMode.Cpu); }
    catch (NotSupportedException) { return; }
    throw new InvalidDataException($"HLG accepted {invalid}.");
}

Reject(VideoStreamCodec.H264AnnexB);
Reject(VideoStreamCodec.Vp9);
foreach (var route in new[] { VideoStreamCodec.HevcAnnexB, VideoStreamCodec.Av1 })
{
    var options = CodecCapabilities.GetHlgVideoEncoderOptions(route);
    if (OperatingSystem.IsLinux() && route == VideoStreamCodec.HevcAnnexB)
    {
        if (options != null || HlgVideoOutput.ProbeEncoder(route, settings).Status != CodecProbeStatus.Unsupported)
            throw new InvalidDataException("Unexpected Linux HEVC software encoder.");
        continue;
    }
    if (options is not { SupportsH264Level: false, SupportsH264Profile: false, MaxBFrames: 0, FixedGopSeconds: null } ||
        !options.SupportsKeyFrameRequest || !options.SupportsLiveBitrate ||
        !options.SupportsOverrides(settings with { GopSize = 45 }) ||
        (CodecCapabilities.GetHlgVideoEncoderOptions(route, "vulkan") != null) !=
            (route == VideoStreamCodec.HevcAnnexB && (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())))
        throw new InvalidDataException($"Incorrect HLG options for {route}.");
    foreach (var invalid in new[] { settings with { MaxBFrames = 1 }, settings with { GopSize = 0 },
        settings with { GopSize = uint.MaxValue }, settings with { H264Profile = 100 }, settings with { H264Level = 41 } })
    {
        if (options.SupportsOverrides(invalid) ||
            HlgVideoOutput.ProbeEncoder(route, invalid).Status != CodecProbeStatus.Unsupported)
            throw new InvalidDataException($"Unexpected {route} HLG overrides: {invalid}.");
    }
}
var rejected = CodecCapabilities.ProbeHlgVideoProviders(settings with { MaxBFrames = 1 });
var small = new VideoLayer(new byte[16 * 16 * 3 / 2], 16, 16, 0, 0, 16, 16);
var crowded = Enumerable.Repeat(small, 129).ToArray();
var routes = new HashSet<(string Backend, VideoStreamCodec Codec)>();
foreach (var format in new[] { VideoStreamCodec.HevcAnnexB, VideoStreamCodec.Av1 })
{
    if (OperatingSystem.IsLinux() || OperatingSystem.IsWindows()) routes.Add(("nvenc", format));
    if (OperatingSystem.IsLinux()) routes.Add(("vaapi", format));
}
if (OperatingSystem.IsLinux() || OperatingSystem.IsWindows())
{
    routes.Add(("vulkan", VideoStreamCodec.HevcAnnexB));
    using var required = new HlgVideoOutput(width, height, VideoStreamCodec.HevcAnnexB, VideoCompositorMode.Cpu, "vulkan")
        { PreferGpuFrames = true };
    // Force packed input without a GPU. The native surface layer limit does not apply to the Vulkan path.
    if (CheckPacked(required, [small], crowded) is not
        [{ Stage: GpuVideoStage.Composition, Reason: GpuVideoFailure.PackedInputRequired },
         { Stage: GpuVideoStage.Composition, Reason: GpuVideoFailure.PackedInputRequired }])
        throw new InvalidDataException("Lost the Vulkan encoder's packed composition decision.");
    try
    {
        using var wrong = required.Registry.CreateEncoder(VideoStreamCodec.HevcAnnexB, settings with { Width = 8 });
        throw new InvalidDataException("Unsupported Vulkan Main10 input selected an SDR encoder.");
    }
    catch (NotSupportedException e) when (e.Message.Contains("Vulkan Video")) { }
}
if (OperatingSystem.IsMacOS()) routes.Add(("video-toolbox", VideoStreamCodec.HevcAnnexB));
if (OperatingSystem.IsWindows()) routes.Add(("media-foundation", VideoStreamCodec.HevcAnnexB));
if (!routes.SetEquals(CodecCapabilities.HlgEncoders) || routes.Count != CodecCapabilities.HlgEncoders.Count ||
    rejected.Count != routes.Count + (OperatingSystem.IsLinux() ? 1 : 2) ||
    routes.Any(route => !rejected.Any(p => p.Backend == route.Backend && p.Codec == route.Codec &&
        p.Mode == CodecProviderMode.Hardware &&
        p.VideoOptions is { MaxBFrames: 0, SupportsKeyFrameRequest: true, SupportsLiveBitrate: true })) ||
    rejected.Select(p => p.Codec).Distinct().Count() != 2 ||
    rejected.Any(p => p.Encoder?.Status != CodecProbeStatus.Unsupported || p.Decoder != null ||
        p.VideoOptions != CodecCapabilities.GetHlgVideoEncoderOptions(p.Codec, p.Backend)) ||
    !rejected.Any(p => p.Codec == VideoStreamCodec.Av1 && p.Provider == "libaom" && p.Mode == CodecProviderMode.Software) ||
    !OperatingSystem.IsLinux() && !rejected.Any(p => p.Backend == null && p.Codec == VideoStreamCodec.HevcAnnexB && (p.Provider, p.Mode) ==
        (OperatingSystem.IsWindows() ? ("Windows HEVC / NVENC", CodecProviderMode.Hardware) :
         ("VideoToolbox", CodecProviderMode.Auto))))
    throw new InvalidDataException("The HLG provider table lost a route, settings or override failure.");
var combined = CodecCapabilities.ProbeHlgVideoProviders(settings with { MaxBFrames = 1 }, includeDecoders: true);
if (combined.Count(p => p.Decoder != null && p.Backend == null) != 2 ||
    combined.Count(p => p.Encoder != null) != rejected.Count ||
    combined.Count(p => p.Decoder != null) != CodecCapabilities.HlgHardwareDecoders.Count + 2 ||
    combined.GroupBy(p => (p.Codec, p.Provider, p.Mode, p.Backend)).Any(group => group.Count() != 1) ||
    CodecCapabilities.HlgHardwareDecoders.Any(route =>
        !combined.Any(p => p.Backend == route.Backend && p.Codec == route.Codec && p.Decoder != null)))
    throw new InvalidDataException("Missing or duplicate HLG encoder/decoder probes.");
foreach (var format in new[] { VideoStreamCodec.HevcAnnexB, VideoStreamCodec.Av1 })
{
    var automaticDecoder = combined.Single(row => row.Codec == format && row.Backend == null && row.Decoder != null);
    var preferred = CodecCapabilities.HlgHardwareDecoders.Where(route => route.Codec == format)
        .Select(route => combined.Single(row => row.Codec == format && row.Backend == route.Backend && row.Decoder != null))
        .FirstOrDefault(row => row.Decoder!.Available);
    if (preferred != null && (automaticDecoder.Provider != preferred.Provider ||
        automaticDecoder.Mode != CodecProviderMode.Auto || !automaticDecoder.Decoder!.Available))
        throw new InvalidDataException($"The automatic {format} HLG probe did not prefer {preferred.Provider}.");
    if (preferred == null && automaticDecoder.Decoder!.Available && format == VideoStreamCodec.Av1 &&
        automaticDecoder is not { Provider: "libaom", Mode: CodecProviderMode.Software })
        throw new InvalidDataException("Missing AV1 HLG software fallback.");
}
if (CodecCapabilities.GetVideoEncoderOptions(VideoStreamCodec.Av1)?.SupportsKeyFrameRequest != true ||
    !OperatingSystem.IsLinux() && CodecCapabilities.GetVideoEncoderOptions(VideoStreamCodec.HevcAnnexB)?.SupportsKeyFrameRequest != true ||
    CodecCapabilities.HardwareEncoders.Any(pair =>
        CodecCapabilities.GetVideoEncoderOptions(pair.Codec, pair.Backend)?.SupportsKeyFrameRequest != true))
    throw new InvalidDataException("Incorrect SDR keyframe control.");
Console.WriteLine("PASS: HLG and SDR controls, provider routes and HLG override rejection");
using (var hevcOutput = new HlgVideoOutput(width, height, VideoStreamCodec.HevcAnnexB, VideoCompositorMode.Cpu))
    if (hevcOutput.Codec != VideoStreamCodec.HevcAnnexB)
        throw new InvalidDataException("Lost the HEVC selection.");
if (HlgVideoOutput.ProbeEncoder(codec, settings with { Width = width + 1 }).Available)
    throw new InvalidDataException("An odd P010 width is not supported.");

try
{
    using var invalid = new HlgVideoOutput(17, 16, VideoCompositorMode.Cpu);
    throw new InvalidDataException("HLG output deferred dimension validation.");
}
catch (ArgumentException) { }
try
{
    // The packed NV12 length fits in an int, but doubling it for P010 overflows.
    using var invalid = new HlgVideoOutput(32768, 32768, VideoCompositorMode.Cpu);
    throw new InvalidDataException("HLG output deferred P010 size validation.");
}
catch (OverflowException) { }

long before = GC.GetAllocatedBytesForCurrentThread();
using (var unused = new HlgVideoOutput(1920, 1080, VideoCompositorMode.Cpu) { PreferGpuFrames = true })
    if (GC.GetAllocatedBytesForCurrentThread() - before >= 1920 * 1080 * 3)
        throw new InvalidDataException("An unused HLG output allocated a packed P010 frame.");

var nv12 = new byte[size * 3 / 2];
Array.Fill(nv12, (byte)128);
VideoLayer[] layers = [new(nv12, width, height, 0, 0, width, height)];

using var cpu = new HlgVideoOutput(width, height, VideoCompositorMode.Cpu);
using var legacy = new HlgVideoOutput(width, height);
using var automatic = new HlgVideoOutput(width, height, codec, VideoCompositorMode.Auto, selected);
if (legacy.Codec != VideoStreamCodec.Av1 || legacy.Compositor.Mode != VideoCompositorMode.Auto ||
    cpu.Codec != VideoStreamCodec.Av1 || automatic.Codec != codec ||
    cpu.Compositor.ActiveMode != VideoCompositorMode.Cpu ||
    automatic.Compositor.Mode != VideoCompositorMode.Auto ||
    ReferenceEquals(cpu.Registry, automatic.Registry))
    throw new InvalidOperationException("Expected independent CPU and automatic HLG destinations.");

var reference = cpu.Compose(layers);
cpu.ComposeSurface(layers, reference, static (buffer, surface) =>
{
    if (surface.Pixels != buffer.AsSpan())
        throw new InvalidDataException("The CPU surface did not reuse the packed P010 buffer.");
});
if (!ReferenceEquals(reference, cpu.Compose(layers)))
    throw new InvalidDataException("Repeated composition replaced the packed P010 buffer.");
Console.WriteLine("PASS: HLG validates dimensions at construction and allocates one packed buffer on demand");
var pixels = automatic.Compose(layers);
if (ReferenceEquals(reference, pixels) || pixels.Length != size * 3)
    throw new InvalidDataException("HLG destinations must retain separate P010 buffers.");
var expected = MemoryMarshal.Cast<byte, ushort>(reference);
var actual = MemoryMarshal.Cast<byte, ushort>(pixels);
if (expected[0] <= (64 << 6) || expected[size] != (512 << 6))
    throw new InvalidDataException("Expected non-black neutral P010.");
for (int i = 0; i < actual.Length; i++)
    if ((actual[i] & 63) != 0 || Math.Abs(actual[i] - expected[i]) > (2 << 6))
        throw new InvalidDataException($"Bad P010 sample {i}.");
if (automatic.Compositor.ActiveMode == VideoCompositorMode.Cpu && !pixels.AsSpan().SequenceEqual(reference))
    throw new InvalidDataException("Automatic CPU fallback differed from forced CPU.");
Console.WriteLine($"PASS: independent {codec} HLG outputs, CPU and Auto ({automatic.Compositor.ActiveMode})");

// Exercise the encoder worker without opening a codec or requiring any native bridge.
static List<GpuVideoDiagnostic?> CheckPacked(HlgVideoOutput output, params VideoLayer[][] scenes)
{
    using var queue = new MediaSendQueue(16, 16);
    using var cancel = new CancellationTokenSource();
    var sink = new DecliningSink();
    List<GpuVideoDiagnostic?> reasons = [];
    for (int i = 0; i < scenes.Length; i++) queue.VideoHlg(TimeSpan.FromTicks(i * (TimeSpan.TicksPerSecond / 30)), scenes[i]);
    queue.Drain();
    queue.SendHlg(sink, new TaskCompletionSource().Task, new(48000, 2), cancel, TimeSpan.FromSeconds(5),
        _ => reasons.Add(output.LastGpuCompositionDiagnostic), output);
    if (sink.Host != scenes.Length || sink.Attempts.Count != 0 || queue.LastGpuReadbackDiagnostic != null)
        throw new InvalidDataException("Packed HLG composition reported a GPU submission.");
    return reasons;
}

using (var disabled = new HlgVideoOutput(16, 16, VideoCompositorMode.Cpu))
using (var native = new HlgVideoOutput(16, 16, codec, VideoCompositorMode.Auto, null, enableVulkan: false)
    { PreferGpuFrames = true })
{
    if (native.LastGpuCompositionDiagnostic != null || CheckPacked(disabled, crowded) is not [null])
        throw new InvalidDataException("Disabled native composition reported a failure.");
    var repeated = CheckPacked(native, crowded, crowded, []);
    if (repeated is not [{ Stage: GpuVideoStage.Composition, Reason: GpuVideoFailure.LayerLimitExceeded }, _, null] ||
        !ReferenceEquals(repeated[0], repeated[1]))
        throw new InvalidDataException("Lost, reallocated or stale HLG layer-limit diagnostic.");
    if (args is ["--missing"] && (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux()) &&
        CheckPacked(native, [small]) is not [{ Reason: GpuVideoFailure.LibraryMissing, Error: not null }])
        throw new InvalidDataException("Missing HLG bridge did not retain its exception.");
    try
    {
        CheckPacked(native, [small with { Alpha = new byte[1] }, small]);
        throw new InvalidDataException("Accepted an invalid mask behind an opaque canvas.");
    }
    catch (ArgumentException) when (native.LastGpuCompositionDiagnostic is
        { Stage: GpuVideoStage.Composition, Error: ArgumentException }) { }
}
Console.WriteLine("PASS: disabled GPU input, per-scene layer limit, cached diagnostic, empty-scene reset and hidden mask validation");

if (args is ["--missing"])
{
    // Run without the native bridges. An SDR encoder must not be selected instead.
    foreach (var output in new[] { cpu, automatic })
    {
        if (HlgVideoOutput.ProbeEncoder(output.Codec, settings).Status != CodecProbeStatus.LibraryMissing)
            throw new InvalidDataException($"Expected a missing {output.Codec} bridge.");
        try { using var unexpected = output.Registry.CreateEncoder(output.Codec, settings); }
        catch (Exception error) when (error.GetBaseException() is DllNotFoundException or EntryPointNotFoundException) { continue; }
        throw new InvalidDataException("Fell through to a default encoder.");
    }
    foreach (var (backend, format) in routes)
    {
        if (backend == "media-foundation") continue; // Uses Windows components only.
        if (HlgVideoOutput.ProbeEncoder(format, settings, backend).Status != CodecProbeStatus.LibraryMissing)
            throw new InvalidDataException($"Expected a missing {backend}/{format} HLG bridge.");
        using var output = new HlgVideoOutput(width, height, format, VideoCompositorMode.Cpu, backend);
        try { using var unexpected = output.Registry.CreateEncoder(format, settings); }
        catch (Exception error) when (error.GetBaseException() is DllNotFoundException or EntryPointNotFoundException) { continue; }
        throw new InvalidDataException($"Missing {backend}/{format} fell through to another encoder.");
    }
    if (OperatingSystem.IsMacOS() &&
        CodecCapabilities.ProbeHlgDecoder(codec, "video-toolbox").Status != CodecProbeStatus.LibraryMissing)
        throw new InvalidDataException("Expected a missing VideoToolbox HEVC HLG decoder bridge.");
    if (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux())
    {
        const VideoStreamCodec hlgCodec = VideoStreamCodec.HevcAnnexB;
        var probe = CodecCapabilities.ProbePublishingEncoder(hlgCodec, settings, true, out var chosen, out var failures);
        if (probe.Available || chosen != null || !failures.Select(f => f.Backend)
                .SequenceEqual(CodecCapabilities.GetPublishingHardware(hlgCodec, settings, true)) ||
            failures.Any(f => f.Reason != GpuVideoFailure.LibraryMissing))
            throw new InvalidDataException("Lost a rejected HLG publishing candidate or fell through to SDR.");
    }
    Console.WriteLine("PASS: missing bridges and no SDR fallback");
}

if (args is [_, var path])
{
    // Inspect the resulting stream with ffprobe for bit depth and color signaling.
    var result = HlgVideoOutput.ProbeEncoder(codec, settings, selected);
    if (!result.Available) throw new InvalidOperationException($"{codec} probe failed.", result.Error);
    if (videoToolbox && !CodecCapabilities.ProbeHlgDecoder(codec, selected!).Available)
        throw new InvalidDataException("VideoToolbox HEVC HLG decoder probe failed.");
    int decoded = 0;
    VideoLayer last = default;
    bool direct = videoToolbox && GpuVideoCapabilities.Probe(width, height).SupportsHlgEncoderRoute(codec, selected);
    using var decoder = videoToolbox ? CodecCapabilities.CreateHlgDecoderRegistry(selected!, codec, preferGpuFrames: direct).HlgDecoder!
        .Create(codec, (frame, _, _) =>
        {
            if (frame.Format != VideoLayerFormat.P010HlgBt2020 || frame.Width != width || frame.Height != height)
                throw new InvalidDataException("Expected a full-size HLG P010 frame.");
            last = new(frame.Pixels, width, height, 0, 0, width, height) { Format = frame.Format };
            decoded++;
        }) : null;
    using var encoder = automatic.Registry.CreateEncoder(codec, settings);
    try
    {
        encoder.Encode(nv12, 0, TimeSpan.TicksPerSecond / 30);
        throw new InvalidDataException("HLG encoder accepted NV12.");
    }
    catch (ArgumentException) { }
    var header = encoder.ReadSequenceHeader();
    if (codec == VideoStreamCodec.Av1 && (header is not { Length: > 4 } || header[0] != 0x81 || (header[2] & 0x40) == 0))
        throw new InvalidDataException("Missing AV1 Main10 sequence header.");
    using var file = File.Create(path);
    const long duration = TimeSpan.TicksPerSecond / 30;
    int written = 0;
    void WritePackets(IReadOnlyList<EncodedSample> packets)
    {
        foreach (var packet in packets)
        {
            if (packet.Timestamp != written * duration || packet.Data.Length == 0 || (written == 0 && packet.IsKeyFrame != true))
                throw new InvalidDataException("Unexpected HLG payload or timestamp.");
            if ((videoToolbox || vulkan) && written == 6 && packet.IsKeyFrame != true)
                throw new InvalidDataException($"{selected} missed the requested HLG keyframe.");
            if (codec == VideoStreamCodec.Av1 && packet.IsKeyFrame != (written is 0 or 6))
                throw new InvalidDataException($"Unexpected {codec} HLG keyframe flag at frame {written}.");
            decoder?.Push(packet.Data, TimeSpan.FromTicks(packet.Timestamp));
            file.Write(packet.Data);
            written++;
        }
    }
    for (int i = 0; i < 12; i++)
    {
        nv12.AsSpan(0, size).Fill((byte)(80 + i * 10));
        // One valid CPU layer exceeds the Vulkan draw-size limit. The same encoder must
        // receive that frame and all subsequent frames without a stream restart.
        layers[0] = layers[0] with { DrawWidth = i == 6 ? 8194 : width };
        var frame = automatic.Compose(layers);
        if (i >= 6 && (automatic.Compositor.ActiveMode != VideoCompositorMode.Cpu ||
            !frame.AsSpan().SequenceEqual(cpu.Compose(layers))))
            throw new InvalidDataException("HLG frame was lost during fallback or the output switched back.");
        if ((vulkan || videoToolbox || codec == VideoStreamCodec.Av1) && i == 6)
        {
            // Reconfiguring the encoder must preserve the one-shot keyframe request.
            encoder.RequestKeyFrame();
            if (encoder.SetTargetBitrate(350_999) != (videoToolbox ? 350_999 : 350_000))
                throw new InvalidDataException($"The {codec} HLG bitrate was not applied.");
        }
        WritePackets(encoder.Encode(frame, i * duration, duration));
    }
    WritePackets(encoder.Drain());
    decoder?.Drain();
    if (videoToolbox && decoded != 12)
        throw new InvalidDataException($"Expected 12 decoded pictures, got {decoded}.");
    if (direct)
    {
        using var output = new HlgVideoOutput(width, height, codec, VideoCompositorMode.Auto, selected, enableVulkan: false) { PreferGpuFrames = true };
        using var second = output.Registry.CreateEncoder(codec, settings);
        var sink = new NativeSink((IGpuVideoEncoder)second);
        using var queue = new MediaSendQueue(width, height);
        using var timeout = new CancellationTokenSource();
        var background = new VideoLayer(nv12, width, height, 0, 0, width, height);
        queue.VideoHlg(TimeSpan.Zero, [background, last]);
        queue.VideoHlg(TimeSpan.FromTicks(duration), [background, last with { CornerRadius = 8 }]);
        queue.VideoHlg(TimeSpan.FromTicks(duration * 2), [background, last with { Opacity = 128 }]);
        queue.VideoHlg(TimeSpan.FromTicks(duration * 3), [background, last with { DrawWidth = width / 2 }]);
        byte[] mask = new byte[width * height];
        Array.Fill(mask, (byte)192);
        var overlay = new VideoLayer(nv12, width, height, 0, 0, width / 2, height / 2, Alpha: mask)
            { Format = VideoLayerFormat.Nv12SrgbBt601, CornerRadius = 8 };
        queue.VideoHlg(TimeSpan.FromTicks(duration * 4), [last, overlay]);
        queue.VideoHlg(TimeSpan.FromTicks(duration * 5), [background, last]); // Declining the original image must not suppress composition.
        // Ninety references to the same 3 MiB host buffer exceed the upload budget
        // without requiring 270 MiB of CPU memory or allocating any native surfaces.
        var large = new VideoLayer(new byte[1024 * 1024 * 3], 1024, 1024, 0, 0, 2, 2)
            { Format = VideoLayerFormat.P010HlgBt2020 };
        // The 195 MiB of P010 and 65 MiB of masks count only in front of the opaque canvas.
        var masked = large with { Alpha = new byte[1024 * 1024] };
        queue.VideoHlg(TimeSpan.FromTicks(duration * 6), [.. Enumerable.Repeat(masked, 65), last, overlay]); // Skipped by sink.
        queue.VideoHlg(TimeSpan.FromTicks(duration * 7), [last, .. Enumerable.Repeat(large, 90)]);
        queue.VideoHlg(TimeSpan.FromTicks(duration * 8), [last, .. Enumerable.Repeat(masked, 65)]);
        // Outside Metal's allowed origin, so the compositor declines after upload.
        // The next host layer backs off, while a retained image is still delivered.
        queue.VideoHlg(TimeSpan.FromTicks(duration * 9), [last, overlay with { X = 8194 }]);
        queue.VideoHlg(TimeSpan.FromTicks(duration * 10), [last, overlay]);
        queue.VideoHlg(TimeSpan.FromTicks(duration * 11), [last with { Alpha = mask }]);
        queue.VideoHlg(TimeSpan.FromTicks(duration * 12), [last]);
        queue.Drain();
        List<GpuVideoDiagnostic?> diagnostics = [];
        var previous = GpuVideoStatistics.Capture();
        queue.SendHlg(sink, new TaskCompletionSource().Task, new MixerAudioFormat(48000, 2),
            timeout, TimeSpan.FromSeconds(5), _ =>
            {
                int index = diagnostics.Count;
                var current = GpuVideoStatistics.Capture();
                if (index <= 6 && current.FrameUploads - previous.FrameUploads != (index is 0 or 5 ? 0 : 1))
                    throw new InvalidDataException($"Unexpected {current.FrameUploads - previous.FrameUploads} host uploads at HLG frame {index}.");
                if (index < 5 && current.FrameReadbacks != previous.FrameReadbacks)
                    throw new InvalidDataException("Unexpected readback during native HLG submission.");
                previous = current;
                diagnostics.Add(output.LastGpuCompositionDiagnostic);
            }, output);
        if (sink.Submissions != 8 || sink.Host != 6 || sink.Packets + second.Drain().Count != 6)
            throw new InvalidDataException("P010 direct, transformed, readback or skipped frame was lost or sent twice.");
        if (diagnostics is not [null, null, null, null, null, null, null,
            { Stage: GpuVideoStage.Upload, Reason: GpuVideoFailure.UploadBudgetExceeded },
            { Stage: GpuVideoStage.Upload, Reason: GpuVideoFailure.UploadBudgetExceeded },
            { Stage: GpuVideoStage.Composition, Reason: GpuVideoFailure.Unsupported },
            { Stage: GpuVideoStage.Upload, Reason: GpuVideoFailure.RetryDeferred },
            { Stage: GpuVideoStage.Upload, Reason: GpuVideoFailure.RetryDeferred }, null])
            throw new InvalidDataException("Incorrect HLG upload budget, composition or retry diagnostic.");
        Console.WriteLine("PASS: native HEVC P010 input, covered layers, transforms, masked SDR overlay, declined frame, skip, upload budget and retry backoff.");

        using var retry = new HlgVideoOutput(width, height, codec, VideoCompositorMode.Auto, selected, enableVulkan: false)
            { PreferGpuFrames = true };
        using var rejectedQueue = new MediaSendQueue(width, height);
        using var cancel = new CancellationTokenSource();
        var declining = new DecliningSink();
        for (int i = 0; i < 6; i++)
        {
            var pts = TimeSpan.FromTicks(duration * i);
            if (i == 2) rejectedQueue.VideoHlg(pts, [background, last]); // Still attempt unchanged decoder input.
            else rejectedQueue.VideoHlg(pts, [last, overlay]);
        }
        rejectedQueue.Drain();
        diagnostics.Clear();
        rejectedQueue.SendHlg(declining, new TaskCompletionSource().Task, new MixerAudioFormat(48000, 2),
            cancel, TimeSpan.FromSeconds(10), _ => diagnostics.Add(retry.LastGpuCompositionDiagnostic), retry);
        if (declining.Host != 6 || !declining.Attempts.SequenceEqual(new[] { 0, 2, 4 }))
            throw new InvalidDataException("Repeated native composition after rejection or missing retry.");
        if (diagnostics is not [null, { Stage: GpuVideoStage.Composition, Reason: GpuVideoFailure.RetryDeferred },
            null, { Reason: GpuVideoFailure.RetryDeferred }, null, { Reason: GpuVideoFailure.RetryDeferred }] ||
            rejectedQueue.LastGpuReadbackDiagnostic?.Reason != GpuVideoFailure.OutputRequestedReadback)
            throw new InvalidDataException("Output rejection, deferred composition and successful retries were conflated.");
        Console.WriteLine("PASS: declined HLG composites back off and retry while unchanged frames remain eligible.");

        // CPU geometry can sample this host image, but Metal uploads are limited to 8192 pixels.
        var wide = new VideoLayer(new byte[8194 * 3], 8194, 2, 0, 0, 16, 16);
        using var uploader = new HlgVideoOutput(16, 16, codec, VideoCompositorMode.Auto, selected, enableVulkan: false)
            { PreferGpuFrames = true };
        if (CheckPacked(uploader, [wide], [small]) is not
            [{ Stage: GpuVideoStage.Upload, Reason: GpuVideoFailure.Unsupported, Error: ArgumentException },
             { Stage: GpuVideoStage.Upload, Reason: GpuVideoFailure.RetryDeferred }])
            throw new InvalidDataException("Recoverable upload failure lost its exception or retry decision.");
    }
    if (written != 12) throw new InvalidDataException($"Expected 12 encoded pictures, got {written}.");
    Console.WriteLine($"PASS: {selected ?? "default"} {codec} Main10 first keyframe and 12 HLG frames through CPU fallback");

    if (codec == VideoStreamCodec.Av1 && OperatingSystem.IsWindows())
    {
        using var sdr = new VideoCodecRegistry().CreateEncoder(codec, settings, "libaom");
        for (int i = 0; i < 6; i++)
        {
            if (i == 3) sdr.RequestKeyFrame();
            var packet = sdr.Encode(nv12, i * duration, duration).Single();
            if (packet.Timestamp != i * duration || packet.IsKeyFrame != (i is 0 or 3))
                throw new InvalidDataException($"Unexpected AV1 SDR timestamp or keyframe flag at frame {i}.");
        }
        Console.WriteLine("PASS: libaom SDR one-shot keyframe request");
    }
}

sealed class NativeSink(IGpuVideoEncoder encoder) : IFormattedMediaMixerOutput, IGpuVideoOutput
{
    public int Submissions, Host, Packets;
    public GpuVideoSubmission SubmitGpuVideo(TimeSpan time, GpuVideoFrame frame)
    {
        int index = Submissions == 7 ? 12 : Submissions;
        Submissions++;
        if (time.Ticks != index * (TimeSpan.TicksPerSecond / 30))
            throw new InvalidDataException("Unexpected native frame timestamp.");
        if (Submissions == 6) return GpuVideoSubmission.Readback;
        if (Submissions == 7) return GpuVideoSubmission.Skipped;
        if (frame.Format != VideoLayerFormat.P010HlgBt2020 || !encoder.CanEncode(frame))
            throw new InvalidDataException("Expected direct P010 input.");
        Packets += encoder.EncodeGpu(frame, time.Ticks, TimeSpan.TicksPerSecond / 30).Count;
        return GpuVideoSubmission.Accepted;
    }

    public void OnVideo(TimeSpan time, ReadOnlySpan<byte> pixels, int width, int height)
    {
        int index = ++Host switch { 1 => 5, 2 => 7, 3 => 8, 4 => 9, 5 => 10, 6 => 11, _ => -1 };
        if (time.Ticks != index * (TimeSpan.TicksPerSecond / 30) || pixels.Length != width * height * 3)
            throw new InvalidDataException("Unexpected fallback size or timestamp.");
    }

    public void OnAudio(TimeSpan time, ReadOnlySpan<short> samples, MixerAudioFormat format) =>
        throw new InvalidDataException("Unexpected audio.");
}

sealed class DecliningSink : IFormattedMediaMixerOutput, IGpuVideoOutput
{
    const long Step = TimeSpan.TicksPerSecond / 30;
    public List<int> Attempts { get; } = [];
    public int Host;

    public GpuVideoSubmission SubmitGpuVideo(TimeSpan time, GpuVideoFrame frame)
    {
        Attempts.Add((int)(time.Ticks / Step));
        return GpuVideoSubmission.Readback;
    }

    public void OnVideo(TimeSpan time, ReadOnlySpan<byte> pixels, int width, int height)
    {
        if (time.Ticks != Host * Step || pixels.Length != width * height * 3)
            throw new InvalidDataException("Missing or duplicate packed P010 delivery.");
        if (++Host == 4) Thread.Sleep(1100); // Let the one-second cooldown expire once.
    }

    public void OnAudio(TimeSpan time, ReadOnlySpan<short> samples, MixerAudioFormat format) =>
        throw new InvalidDataException("Unexpected audio.");
}
