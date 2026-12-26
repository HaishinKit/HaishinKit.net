using System.Runtime.InteropServices;
using HaishinKit.Codecs;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Mixer.Screens;
using HaishinKit.Mixer.Video;
using HaishinKit.Streaming;

if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();
if (args is ["--mach-send", var ack, var seed]) { MachProcessCheck.Send(ack, int.Parse(seed)); return; }
if (args is ["--mach-process"]) { MachProcessCheck.Receive(); return; }
if (!AppleVideoFrame.IsSupported) throw new NotSupportedException("No Metal device or surface bridge.");

if (args is ["--buffer"])
{
    CheckWindow(1920, 1080, 60, 20);
    CheckWindow(3840, 2160, 30, 11);
    CheckWindow(160, 96, 60, 3, 160 * 96 * 3 / 2 * 3);
    CheckWindow(1920, 1080, 60, 20, hlg: true);
    CheckWindow(3840, 2160, 30, 11, hlg: true);
    CheckWindow(160, 96, 60, 3, 160 * 96 * 3 * 3, hlg: true);
    CheckWindow(160, 96, 60, 1, 1, hlg: true);
    return;
}

const int w = 160, h = 96;
const long step = TimeSpan.TicksPerSecond / 30;
const VideoLayerFormat sdr = VideoLayerFormat.Nv12Bt601, hdr = VideoLayerFormat.P010HlgBt2020;
var input = new byte[w*h*3/2];
new Random(9742).NextBytes(input);
var beforeTransfer = GpuVideoStatistics.Capture();
Reject<ArgumentException>(() => AppleVideoFrame.Upload(w, h, sdr, input.AsSpan(1)).Dispose());
if (GpuVideoStatistics.Capture().FrameUploads != beforeTransfer.FrameUploads)
    throw new InvalidDataException("Counted a rejected upload.");
using var source = AppleVideoFrame.Upload(w, h, sdr, input);
using var retained = source.Retain();
source.Dispose();
Reject<ObjectDisposedException>(() => source.Retain());
if (retained.TryCopyTo(input.AsSpan(1))) throw new InvalidDataException("Short readback succeeded.");
if (GpuVideoStatistics.Capture().FrameReadbacks != beforeTransfer.FrameReadbacks)
    throw new InvalidDataException("Counted a rejected readback.");
using (var port = retained.ExportMachPort())
{
    var name = (uint)port.DangerousGetHandle();
    Reject<InvalidOperationException>(() => AppleVideoFrame.ImportMachPort(name, w+2, h, sdr));
    Reject<InvalidOperationException>(() => AppleVideoFrame.ImportMachPort(name, w, h, hdr));
    using var imported = AppleVideoFrame.ImportMachPort(name, w, h, sdr);
    port.Dispose();
    Check(imported, input);
}
var afterTransfer = GpuVideoStatistics.Capture();
if (afterTransfer.FrameUploads - beforeTransfer.FrameUploads != 1 ||
    afterTransfer.FrameReadbacks - beforeTransfer.FrameReadbacks != 1)
    throw new InvalidDataException("Expected one successful upload and one readback across Mach port transfer.");

using var mixed = AppleVideoFrame.Compose(w, h, [new(retained, -16, 2, 148, h, 223), new(retained, 26, -22, w, 60, 97)]);
var expected = new byte[input.Length];
new Nv12Compositor().Compose(w, h, [new(input,w,h,-16,2,148,h,223), new(input,w,h,26,-22,w,60,97)], expected);
Check(mixed, expected);
var caps = GpuVideoCapabilities.Probe(w, h, out var diagnostics);
GpuVideoLayer[] scene = [new(retained, -16, 2, 148, h, 223), new(retained, 26, -22, w, 60, 97)];
if (caps.Storage != VideoSurfaceStorage.IOSurface || caps.MaximumLayers != 128 ||
    !caps.SupportsEncoderRoute(VideoStreamCodec.H264AnnexB) || caps.SupportsEncoderRoute(VideoStreamCodec.Av1) ||
    !caps.SupportsHlgEncoderRoute(VideoStreamCodec.HevcAnnexB, "video-toolbox") ||
    caps.SupportsHlgEncoderRoute(VideoStreamCodec.Av1) || caps.SupportsHlgEncoderRoute(VideoStreamCodec.HevcAnnexB, "x265") ||
    !caps.SupportsDecoderRoute(VideoStreamCodec.H264AnnexB) || !caps.SupportsDecoderRoute(VideoStreamCodec.HevcAnnexB) ||
    !caps.SupportsDecoderRoute(VideoStreamCodec.HevcAnnexB, "video-toolbox") ||
    !caps.SupportsDecoderRoute(VideoStreamCodec.Av1, "video-toolbox") ||
    !caps.SupportsDecoderRoute(VideoStreamCodec.Av1) ||
    caps.SupportsDecoderRoute(VideoStreamCodec.Av1, "vaapi") ||
    caps.SupportsDecoderRoute(VideoStreamCodec.H264AnnexB, "nvdec") ||
    !GpuVideoCapabilities.CanCompose(w, h, scene) || GpuVideoCapabilities.CanCompose(w, h, [scene[0] with { X = 1 }]))
    throw new InvalidDataException("Platform capability or placement mismatch.");
using (var auto = new VideoCompositor())
using (var cpu = new VideoCompositor(VideoCompositorMode.Cpu))
{
    using var result = auto.TryComposeGpu(w, h, scene) as AppleVideoFrame ?? throw new InvalidDataException();
    Check(result, expected);
    if (cpu.TryComposeGpu(w, h, scene) != null) throw new InvalidDataException("Ignored CPU selection.");
    var mixer = new HaishinKit.Mixer.MediaMixer(w, h, auto);
    var sink = new DirectSink();
    mixer.RegisterOutput(sink);
    var beforeMix = GpuVideoStatistics.Capture();
    if (mixer.MixGpuVideo(scene, new byte[input.Length], default, out var reason) != 1 || reason != null || sink.Count != 1)
        throw new InvalidDataException("Native composition missed output.");
    var nativeMix = GpuVideoStatistics.Capture();
    if (nativeMix.MixerComposedFrames - beforeMix.MixerComposedFrames != 1 ||
        nativeMix.MixerPassthroughFrames != beforeMix.MixerPassthroughFrames ||
        nativeMix.MixerDirectSubmissions - beforeMix.MixerDirectSubmissions != 1 ||
        nativeMix.FrameReadbacks != beforeMix.FrameReadbacks ||
        nativeMix.MixerCompositionFallbacks != beforeMix.MixerCompositionFallbacks)
        throw new InvalidDataException("Expected one direct Metal submission without fallback or readback.");
    var explicitNv12 = new HaishinKit.Mixer.MediaMixer(w, h, new Nv12Compositor());
    var host = new byte[input.Length];
    if (explicitNv12.MixGpuVideo(scene, host, default, out reason) != 0 ||
        reason?.Reason != GpuVideoFailure.PackedInputRequired || !host.AsSpan().SequenceEqual(expected))
        throw new InvalidDataException("Native composition bypassed the requested NV12 compositor.");
    var cpuMix = GpuVideoStatistics.Capture();
    if (cpuMix.MixerCompositionFallbacks - nativeMix.MixerCompositionFallbacks != 1 ||
        cpuMix.FrameReadbacks - nativeMix.FrameReadbacks != 1 ||
        cpuMix.MixerOutputReadbacks != nativeMix.MixerOutputReadbacks)
        throw new InvalidDataException("Expected one CPU fallback with a shared readback for both placements.");
}
Console.WriteLine("PASS: shared capability checks, Metal layer parity, explicit CPU and one native mixer delivery.");
Check(retained, input);
TestMessage(retained, input);
Reject<ArgumentException>(() => AppleVideoFrame.Compose(w, h, [new(retained, 1, 0, w, h)]));
Console.WriteLine("PASS: IOSurface Mach port import, geometry and format rejection, retain/dispose and Metal NV12 parity.");

if (args is ["--legacy-bridge"])
{
    var masked = scene[0] with { CornerRadius = 8 };
    if (diagnostics is not [{ Stage: GpuVideoStage.MaskedComposition, Reason: GpuVideoFailure.LibraryMissing }] ||
        caps.SupportsMasks || GpuVideoCapabilities.CanCompose(w, h, [masked]) || GpuVideoCapabilities.CanComposeHlg(w, h, scene))
        throw new InvalidDataException("Legacy bridge advertised mask or HLG support.");
    Reject<NotSupportedException>(() => AppleVideoFrame.Compose(w, h, [masked]));
    Console.WriteLine("PASS: legacy bridge accepts rectangular NV12 and rejects extended scenes.");
    return;
}
if (diagnostics.Count != 0 || !caps.SupportsMasks) throw new InvalidDataException("Metal mask probe failed.");
CheckScenes(retained, input);
if (args is ["--scenes"]) return;

// StreamSession / AssetScreenObject compatibility. Keep a native frame past eviction,
// then read published host pixels after reset and teardown.
foreach (var (codec, selection) in new[] { (VideoStreamCodec.H264AnnexB, "registered"),
    (VideoStreamCodec.H264AnnexB, "automatic"), (VideoStreamCodec.H264AnnexB, "video-toolbox"),
    (VideoStreamCodec.HevcAnnexB, "automatic"), (VideoStreamCodec.HevcAnnexB, "video-toolbox") })
{
    int budget = GpuPlaybackDecoderFactory.DefaultMaximumRetainedBytes;
    var registry = selection == "video-toolbox"
        ? CodecCapabilities.CreateHardwareDecoderRegistry(selection, codec, budget)
        : new VideoCodecRegistry { SdrMaximumRetainedBytes = budget };
    if (selection == "registered") registry.Register(new GpuPlaybackDecoderFactory(codec));
    using var encoder = VideoCodec.CreateEncoder(codec, new(w, h, 30, 400000));
    var layers = new List<VideoLayer>();
    using var player = VideoCodec.CreateDecoder(codec, (picture, time, duration) =>
    {
        var layer = new VideoLayer(picture.Pixels, w, h, 0, 0, w, h);
        using var frame = GpuPlaybackDecoderFactory.Retain(layer) ?? throw new InvalidDataException("Missing native frame.");
        if (frame.Storage != VideoSurfaceStorage.IOSurface || frame.Width != w || frame.Height != h)
            throw new InvalidDataException("Wrong GPU playback layout.");
        layers.Add(layer);
    }, registry);
    for (int i = 0; i < 18; i++)
        foreach (var packet in ((IGpuVideoEncoder)encoder).EncodeGpu(retained, i * step, step))
            player.Push(packet.Data, TimeSpan.FromTicks(packet.Timestamp));
    foreach (var packet in encoder.Drain()) player.Push(packet.Data, TimeSpan.FromTicks(packet.Timestamp));
    player.Drain();
    if (layers.Count != 18 || GpuPlaybackDecoderFactory.Retain(layers[0]) != null)
        throw new InvalidDataException("Playback did not bound native retention.");
    using var lastFrame = GpuPlaybackDecoderFactory.Retain(layers[^1]) ?? throw new InvalidDataException();
    if (codec == VideoStreamCodec.HevcAnnexB) CheckHlgConversion(layers[^1], 0);
    player.Reset();
    player.Dispose();
    Check((AppleVideoFrame)lastFrame, layers[^1].Pixels.ToArray());
    if (codec == VideoStreamCodec.HevcAnnexB) CheckHlgConversion(layers[0], 1);
    Console.WriteLine($"PASS: {codec} {selection} GPU playback, retain, eviction, reset and host access after decoder shutdown.");

    void CheckHlgConversion(VideoLayer layer, int expectedUploads)
    {
        // Metal can convert the retained NV12 image directly. Eviction leaves one host image to upload.
        using var output = new HlgVideoOutput(w, h, codec, VideoCompositorMode.Auto, "video-toolbox") { PreferGpuFrames = true };
        using var queue = new HaishinKit.Mixer.MediaSendQueue(w, h);
        using var timeout = new CancellationTokenSource();
        var sink = new DirectSink();
        var before = GpuVideoStatistics.Capture();
        // The decoded SDR canvas covers the host layer, even when it needs an upload itself.
        queue.VideoHlg(default, [new(input, w, h, 0, 0, w, h), layer]);
        queue.Drain();
        queue.SendHlg(sink, new TaskCompletionSource().Task, new(48000, 2), timeout, TimeSpan.FromSeconds(5), _ => { }, output);
        var after = GpuVideoStatistics.Capture();
        if (sink.Count != 1 || sink.LastFormat != hdr || output.LastGpuCompositionDiagnostic != null ||
            queue.LastGpuReadbackDiagnostic != null)
            throw new InvalidDataException($"Expected a single native P010 submission during {selection} SDR to HLG conversion.");
        if (after.PlaybackReuploads - before.PlaybackReuploads != expectedUploads ||
            after.FrameUploads - before.FrameUploads != expectedUploads || after.FrameReadbacks != before.FrameReadbacks)
            throw new InvalidDataException($"Expected {expectedUploads} uploads and no readback during {selection} SDR to HLG conversion.");
    }
}

foreach (var (codec, hlg) in new[] { (VideoStreamCodec.H264AnnexB, false), (VideoStreamCodec.HevcAnnexB, false), (VideoStreamCodec.HevcAnnexB, true) })
{
    var bytes = new byte[input.Length * (hlg ? 2 : 1)];
    if (hlg)
    {
        var values = MemoryMarshal.Cast<byte, ushort>(bytes.AsSpan());
        values[..(w*h)].Fill(80 << 8);
        values[(w*h)..].Fill(128 << 8);
    }
    else
    {
        bytes.AsSpan(0, w*h).Fill(80);
        bytes.AsSpan(w*h).Fill(128);
    }
    using var raw = AppleVideoFrame.Upload(w, h, hlg ? hdr : sdr, bytes);
    using var port = raw.ExportMachPort();
    using var imported = AppleVideoFrame.ImportMachPort((uint)port.DangerousGetHandle(), w, h, raw.Format);
    Check(imported, bytes);
    using var hlgOutput = hlg ? new HlgVideoOutput(w, h, codec, VideoCompositorMode.Cpu, "video-toolbox") : null;
    var registry = hlgOutput?.Registry ?? CodecCapabilities.CreateHardwareRegistry("video-toolbox", codec);
    using var encoder = VideoCodec.CreateEncoder(codec, new(w, h, 30, 400000), registry);
    using var relay = VideoCodec.CreateEncoder(codec, new(w, h, 30, 400000), registry);
    int received = 0;
    GpuVideoFrame? last = null;
    VideoLayer lastHlg = default;
    int played = 0;
    using var player = hlg ? CodecCapabilities.CreateHlgDecoderRegistry("video-toolbox", codec, preferGpuFrames: true)
        .HlgDecoder!.Create(codec, (picture, pts, duration) =>
        {
            lastHlg = new VideoLayer(picture.Pixels, w, h, 0, 0, w, h) { Format = picture.Format };
            using var retainedPicture = GpuPlaybackDecoderFactory.Retain(lastHlg);
            if (retainedPicture?.Format != hdr || pts.Ticks != played * step || duration.Ticks <= 0 ||
                HlgSdrConverter.Convert(picture).Pixels.Length != input.Length)
                throw new InvalidDataException("Native HLG playback or preview missing.");
            played++;
        }) : null;
    using var decoder = VideoCodec.CreateGpuDecoder(codec, (frame, pts, duration) =>
    {
        if (frame.Storage != VideoSurfaceStorage.IOSurface || frame.Format != raw.Format || frame.Width != w ||
            frame.Height != h || pts.Ticks != received * step || duration.Ticks <= 0)
            throw new InvalidDataException("Unexpected GPU frame or timing.");
        using var composed = AppleVideoFrame.Compose(w, h, [new(frame, 0, 0, w, h)]);
        var output = ((IGpuVideoEncoder)relay).EncodeGpu(composed, pts.Ticks, duration.Ticks).Single();
        if (output.Timestamp != pts.Ticks) throw new InvalidDataException("Relay changed timing.");
        last?.Dispose();
        last = frame.Retain();
        received++;
    }, hlg);
    for (int i = 0; i < 12; i++)
    {
        if (i == 6) { encoder.SetTargetBitrate(500000); encoder.RequestKeyFrame(); }
        var packet = ((IGpuVideoEncoder)encoder).EncodeGpu(imported, i * step, step).Single();
        if (i % 6 == 0 && packet.IsKeyFrame != true) throw new InvalidDataException("Missing keyframe.");
        decoder.Push(packet.Data, TimeSpan.FromTicks(packet.Timestamp));
        player?.Push(packet.Data, TimeSpan.FromTicks(packet.Timestamp));
    }
    decoder.Drain();
    decoder.Dispose();
    if (player != null)
    {
        player.Drain();
        player.Reset();
        GpuPlaybackDecoderFactory.CopyPixels(lastHlg, bytes);
        if (played != 12 || GpuPlaybackDecoderFactory.Retain(lastHlg) != null || Math.Abs(bytes[1] - 80) > 8)
            throw new InvalidDataException("P010 playback readback lost after reset.");
        Console.WriteLine("PASS: GPU HLG playback registry, P010 retention, SDR preview and post-reset readback.");
    }
    using (last)
    {
        if (received != 12 || !last!.TryCopyTo(bytes) || Math.Abs(bytes[hlg ? 1 : 0] - 80) > 8)
            throw new InvalidDataException("Decoded pixels or frame count mismatch.");
    }
    Console.WriteLine($"PASS: {codec} HLG={hlg}, 12 frames IOSurface → VideoToolbox → IOSurface → encoder, retained final frame after decoder disposal.");
}

static void CheckScenes(AppleVideoFrame frame, byte[] nv12)
{
    var random = new Random(7361);
    var alpha = new byte[w * h];
    random.NextBytes(alpha);
    var screen = new Screen([new ScreenObject(Guid.NewGuid(), "Aspect fill", ScreenPlacement.AspectFill(36, 8, 82, 80),
        _ => new ScreenFrame(nv12, w, h, alpha), Opacity: 181) { CornerRadius = 17.5 }]);
    var fill = screen.VideoAt(0)[0];
    var full = new VideoLayer(nv12, w, h, 0, 0, w, h);
    var expected = new byte[nv12.Length];
    using var mixer = new VideoCompositor();
    foreach (VideoLayer[] layers in new VideoLayer[][] {
        [full with { CornerRadius = 11.75 }], [full with { Alpha = alpha }],
        [full with { Alpha = alpha }, full with { Opacity = 96 }],
        [full with { Opacity = 177 }], [full, fill] })
    {
        new Nv12Compositor().Compose(w, h, layers, expected);
        var gpu = layers.Select(layer => new GpuVideoLayer(frame, layer)).ToArray();
        using var result = mixer.TryComposeGpu(w, h, gpu) as AppleVideoFrame ?? throw new InvalidDataException("No masked Metal output.");
        Check(result, expected);
    }
    var invalid = new GpuVideoLayer(frame, full) { Alpha = alpha.AsMemory(1) };
    if (GpuVideoCapabilities.CanCompose(w, h, [invalid]) || GpuVideoCapabilities.CanComposeHlg(w, h, [invalid]))
        throw new InvalidDataException("Short alpha accepted.");
    Reject<ArgumentException>(() => AppleVideoFrame.Compose(w, h, [invalid]));

    var p010 = new byte[w * h * 3];
    var words = MemoryMarshal.Cast<byte, ushort>(p010.AsSpan());
    for (int i = 0; i < words.Length; i++) words[i] = (ushort)(random.Next(64, i < w * h ? 941 : 961) << 6);
    using var source = AppleVideoFrame.Upload(w, h, hdr, p010);
    var baseLayer = new VideoLayer(p010, w, h, 0, 0, w, h) { Format = hdr };
    var overlay = baseLayer with { X = -24, Y = 16, DrawWidth = 130, Opacity = 163, Alpha = alpha, CornerRadius = 12 };
    using var output = new HlgVideoOutput(w, h, VideoStreamCodec.HevcAnnexB, VideoCompositorMode.Auto, "video-toolbox") { PreferGpuFrames = true };
    using var encoder = VideoCodec.CreateEncoder(output.Codec, new(w, h, 30, 400000), output.Registry);
    var reference = new byte[p010.Length];
    var actual = new byte[p010.Length];
    int index = 0, maxDiff = 0;
    VideoLayer[][] cases = [
        [overlay], [baseLayer, overlay], [full], [full, baseLayer],
        [baseLayer, fill with { Format = VideoLayerFormat.Nv12Bt709 }],
        [baseLayer, full with { Alpha = alpha }, fill with { Format = VideoLayerFormat.Nv12SrgbBt601 }, overlay]
    ];
    foreach (var layers in cases)
    {
        var gpu = layers.Select(layer => new GpuVideoLayer(layer.Format == hdr ? source : frame, layer)).ToArray();
        using var result = output.Compositor.TryComposeGpu(w, h, gpu) ?? throw new InvalidDataException("No Metal HLG output.");
        if (result.Format != hdr || result.Storage != VideoSurfaceStorage.IOSurface ||
            ((IGpuVideoEncoder)encoder).EncodeGpu(result, index++ * step, step).Count != 1 || !result.TryCopyTo(actual))
            throw new InvalidDataException("Missing Metal P010 surface or direct Main10 frame.");
        P010HlgCompositor.Compose(w, h, layers, reference);
        var codes = MemoryMarshal.Cast<byte, ushort>(actual);
        var target = MemoryMarshal.Cast<byte, ushort>(reference);
        for (int i = 0; i < codes.Length; i++)
        {
            int diff = Math.Abs(codes[i] - target[i]) >> 6;
            if ((codes[i] & 63) != 0 || diff > 2)
                throw new InvalidDataException($"HLG scene {index}, sample {i}: {codes[i] >> 6} != {target[i] >> 6}");
            maxDiff = Math.Max(maxDiff, diff);
        }
    }
    // Exercise the worker's host upload path, including preservation of the SDR transfer tag.
    using var queue = new HaishinKit.Mixer.MediaSendQueue(w, h);
    using var timeout = new CancellationTokenSource();
    var sink = new DirectSink { Expected = actual };
    // The opaque P010 canvas hides the extra SDR image. The masked SDR canvas above it does not.
    var before = GpuVideoStatistics.Capture();
    queue.VideoHlg(default, [full, .. cases[^1]]);
    queue.Drain();
    queue.SendHlg(sink, new TaskCompletionSource().Task, new(48000, 2), timeout, TimeSpan.FromSeconds(5), _ => { }, output);
    if (sink.Count != 1 || GpuVideoStatistics.Capture().FrameUploads - before.FrameUploads != cases[^1].Length)
        throw new InvalidDataException("Expected one direct HLG delivery with only visible host layers uploaded.");
    Console.WriteLine($"PASS: exact Metal NV12 masks and aspect fill, {index} Metal HLG scenes → Main10, max P010 error {maxDiff}.");
}

static void Check(AppleVideoFrame frame, byte[] expected)
{
    var actual = new byte[expected.Length];
    if (!frame.TryCopyTo(actual)) throw new InvalidDataException("Failed readback.");
    for (int i = 0; i < actual.Length; i++)
        if (actual[i] != expected[i]) throw new InvalidDataException($"Pixel {i}: {actual[i]} != {expected[i]}");
}

static void Reject<T>(Action action) where T: Exception
{
    try { action(); }
    catch (T) { return; }
    throw new InvalidOperationException($"Expected {typeof(T).Name}.");
}

static void TestMessage(AppleVideoFrame frame, byte[] expected)
{
    const string library = "/usr/lib/libSystem.B.dylib";
    [DllImport(library)] static extern int mach_port_allocate(uint task, int right, out uint name);
    [DllImport(library)] static extern int mach_port_insert_right(uint task, uint name, uint right, uint type);
    [DllImport(library)] static extern int mach_port_get_refs(uint task, uint name, int right, out uint refs);
    [DllImport(library)] static extern int mach_port_destroy(uint task, uint name);
    nint handle = NativeLibrary.Load(library);
    uint task = (uint)Marshal.ReadInt32(NativeLibrary.GetExport(handle, "mach_task_self_"));
    NativeLibrary.Free(handle);
    if (mach_port_allocate(task, 1, out uint name) != 0) throw new IOException("Receive right unavailable.");
    try
    {
        if (mach_port_insert_right(task, name, name, 20) != 0 ||
            AppleSurfaceChannel.TryReceive(name, out _, out _) ||
            !AppleSurfaceChannel.TrySend(name, frame, 40) ||
            !AppleSurfaceChannel.TryReceive(name, out var received, out long sequence) || sequence != 40)
            throw new IOException("Mach message transfer failed.");
        using (received) Check(received, expected);
        if (AppleSurfaceChannel.TryReceive(name, out _, out _)) throw new IOException("Unexpected duplicate message.");
        if (mach_port_get_refs(task, name, 0, out uint initial) != 0)
            throw new IOException("Cannot inspect the destination send right.");
        int queued = 0;
        while (queued < 1024 && AppleSurfaceChannel.TrySend(name, frame, queued)) queued++;
        if (queued is 0 or 1024) throw new IOException("Unexpected Mach queue capacity.");
        for (int i = 0; i < 1000; i++)
            if (AppleSurfaceChannel.TrySend(name, frame, i)) throw new IOException("Send to a full queue succeeded.");
        if (mach_port_get_refs(task, name, 0, out uint after) != 0 || initial != after)
            throw new IOException($"Mach send reference count changed from {initial} to {after}.");
        for (int i = 0; i < queued; i++)
        {
            if (!AppleSurfaceChannel.TryReceive(name, out var next, out sequence) || sequence != i)
                throw new IOException("Mach queue lost an accepted picture.");
            using (next) Check(next, expected);
        }
        Console.WriteLine("PASS: Mach message rights, sequence and 1000 full-queue retries.");
    }
    finally { mach_port_destroy(task, name); }
}

static void CheckWindow(int width, int height, int fps, int count, int? bytes = null, bool hlg = false)
{
    var codec = hlg ? VideoStreamCodec.HevcAnnexB : VideoStreamCodec.H264AnnexB;
    var format = hlg ? VideoLayerFormat.P010HlgBt2020 : VideoLayerFormat.Nv12Bt601;
    var input = new byte[width * height * 3 / (hlg ? 1 : 2)];
    if (hlg)
    {
        var words = MemoryMarshal.Cast<byte, ushort>(input.AsSpan());
        words[..(width * height)].Fill(85 << 8);
        words[(width * height)..].Fill(128 << 8);
    }
    else
    {
        input.AsSpan(0, width * height).Fill(85);
        input.AsSpan(width * height).Fill(128);
    }
    using var source = AppleVideoFrame.Upload(width, height, format, input);
    using var hlgOutput = hlg ? new HlgVideoOutput(width, height, codec, VideoCompositorMode.Cpu, "video-toolbox") : null;
    using var encoder = VideoCodec.CreateEncoder(codec, new(width, height, fps, 8000000), hlgOutput?.Registry);
    int seen = 0;
    VideoLayer first = default;
    IVideoDecoderFactory factory = hlg
        ? (bytes.HasValue ? CodecCapabilities.CreateHlgDecoderRegistry("video-toolbox", codec, true, bytes.Value)
            : CodecCapabilities.CreateHlgDecoderRegistry("video-toolbox", codec, true)).HlgDecoder!
        : bytes.HasValue ? new GpuPlaybackDecoderFactory(codec) { MaximumRetainedBytes = bytes.Value }
            : new GpuPlaybackDecoderFactory(codec);
    using var decoder = factory.Create(codec, (picture, time, duration) =>
    {
        if (picture.Format != format) throw new InvalidDataException("Incorrect playback format.");
        if (seen++ == 0) first = new(picture.Pixels, width, height, 0, 0, width, height) { Format = format };
        using var lease = GpuPlaybackDecoderFactory.Retain(first);
        if ((lease != null) != (seen <= count)) throw new InvalidDataException($"Wrong GPU retention at {seen}.");
    });
    long step = TimeSpan.TicksPerSecond / fps;
    for (int i = 0; i <= count; i++)
        foreach (var packet in ((IGpuVideoEncoder)encoder).EncodeGpu(source, i * step, step))
            decoder.Push(packet.Data, TimeSpan.FromTicks(packet.Timestamp));
    foreach (var packet in encoder.Drain()) decoder.Push(packet.Data, TimeSpan.FromTicks(packet.Timestamp));
    decoder.Drain();
    decoder.Reset();
    if (seen != count + 1 || Math.Abs(first.Pixels.Span[hlg ? 1 : 0] - 85) > 8)
        throw new InvalidDataException("Missing output or unreadable evicted frame.");
    Console.WriteLine($"PASS: {format} {width}x{height} {fps} fps retained through {count} pictures, then evicted and readable.");
}

sealed class DirectSink : HaishinKit.Mixer.IFormattedMediaMixerOutput, IGpuVideoOutput
{
    public int Count;
    public VideoLayerFormat LastFormat;
    public byte[]? Expected;
    public GpuVideoSubmission SubmitGpuVideo(TimeSpan time, GpuVideoFrame frame)
    {
        if (frame is not AppleVideoFrame) throw new InvalidDataException();
        LastFormat = frame.Format;
        if (Expected != null)
        {
            var actual = new byte[Expected.Length];
            if (frame.Format != VideoLayerFormat.P010HlgBt2020 || !frame.TryCopyTo(actual) || !actual.AsSpan().SequenceEqual(Expected))
                throw new InvalidDataException("Queue did not deliver the composed Metal P010 scene.");
        }
        Count++;
        return GpuVideoSubmission.Accepted;
    }
    public void OnVideo(TimeSpan time, ReadOnlySpan<byte> pixels, int width, int height) => throw new InvalidDataException();
    public void OnAudio(TimeSpan time, ReadOnlySpan<short> samples, HaishinKit.Mixer.Audio.MixerAudioFormat format) =>
        throw new InvalidDataException();
}
