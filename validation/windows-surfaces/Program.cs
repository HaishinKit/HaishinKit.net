using System.Diagnostics;
using System.Runtime.InteropServices;
using HaishinKit.Codecs;
using HaishinKit.Codecs.MediaFoundation;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Mixer.Video;
using HaishinKit.Streaming;
using Microsoft.Win32.SafeHandles;

const int width = 640, height = 368;
const long duration = TimeSpan.TicksPerSecond / 30;
const VideoStreamCodec codec = VideoStreamCodec.H264AnnexB;
var settings = new VideoEncoderSettings(width, height, 30, 1200000);
if (!typeof(GpuVideoFrame).IsAssignableFrom(typeof(DxgiNv12Frame)) ||
    !typeof(IGpuVideoEncoder).IsAssignableFrom(typeof(MediaFoundationDxgiVideoCodec)))
    throw new InvalidDataException("Missing DXGI contracts.");
Reject<ArgumentNullException>(() => new MediaFoundationDxgiEncoderFactory(null!));
Reject<ArgumentNullException>(() => CodecCapabilities.CreateHardwareRegistry("media-foundation", codec, null!));
// Registration and codec checks must not touch the D3D11 adapter.
var borrowed = (DxgiVideoDevice)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(DxgiVideoDevice));
Reject<NotSupportedException>(() => CodecCapabilities.CreateHardwareRegistry("media-foundation", VideoStreamCodec.Av1, borrowed));
Reject<NotSupportedException>(() => new HlgVideoOutput(width, height, VideoStreamCodec.Av1,
    VideoCompositorMode.Cpu, "media-foundation", borrowed));
Reject<NotSupportedException>(() => CodecCapabilities.CreateHardwareRegistry("vulkan", codec, borrowed));
Reject<NotSupportedException>(() => new HlgVideoOutput(width, height, VideoStreamCodec.HevcAnnexB,
    VideoCompositorMode.Cpu, "vulkan", borrowed));
DxgiHlgCheck.CheckPublishing(borrowed);
var hardwareRegistry = CodecCapabilities.CreateHardwareRegistry("media-foundation", codec, borrowed);
Reject<NotSupportedException>(() => hardwareRegistry.CreateEncoder(codec, settings with { H264Profile = 110 }));
Reject<ArgumentNullException>(() => new MediaFoundationDxgiVideoCodec(null!, false, settings));
Reject<ArgumentNullException>(() => new MediaFoundationDxgiDecoder(null!, codec, null!));
if (DxgiNv12Frame.CanCompose(width, height, []) ||
    GpuVideoCapabilities.CanComposeHlg(854, 480, [default]) ||
    DxgiNv12Frame.CanCompose(width, height, [default]))
    throw new InvalidDataException("Invalid D3D11 composition accepted.");
Reject<NotSupportedException>(() => DxgiNv12Frame.Compose(width, height, []));
var checkResource = typeof(DxgiVideoDevice).GetMethod("CheckResourceCreation",
    System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.CreateDelegate<Action<int>>();
var recoverable = typeof(GpuVideoCapabilities).GetMethod("Recoverable",
    System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.CreateDelegate<Func<Exception, bool>>();
checkResource(0);
const int deviceMemory = unchecked((int)0x8007000E);
try { checkResource(deviceMemory); throw new InvalidDataException("D3D11 allocation failure ignored."); }
catch (COMException error) when (error.HResult == deviceMemory && recoverable(error)) { }
if (recoverable(new OutOfMemoryException())) throw new InvalidDataException("Managed OOM swallowed.");
Console.WriteLine("PASS: Windows GPU contracts, device allocation fallback and construction guards");
Reject<ArgumentNullException>(() => new MediaFoundationHlgEncoderFactory(null!));
Reject<NotSupportedException>(() => VideoCodec.CreateGpuDecoder(null!, codec, (_, _, _) => { }, hlg: true));
PlaybackColorCheck.Run(fullHd: args is ["--mf-host-1080p"]);
HlgDrainCheck.Run();
MediaFoundationDrainCheck.Run(fullHd: args is ["--mf-host-1080p"]);
MediaFoundationOutputCheck.Run();
VulkanDxgiCleanupCheck.Run();
DxgiHlgCheck.Run();
var playback = new VideoCodecRegistry();
var hevc = new GpuPlaybackDecoderFactory(VideoStreamCodec.HevcAnnexB);
playback.Register(hevc);
var getFourCc = typeof(HaishinKit.Streaming.Rtmp.RtmpInput).GetMethod("GetPlaybackFourCc",
    System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
bool AdvertisesHevc(VideoCodecRegistry codecs) =>
    ((string[])getFourCc.Invoke(null, [null, false, false, codecs])!).Contains("hvc1");
bool available = AdvertisesHevc(new VideoCodecRegistry());
bool hevcSupported = hevc.IsAvailable(VideoStreamCodec.HevcAnnexB) ||
    new NvdecVideoDecoderFactory().IsAvailable(VideoStreamCodec.HevcAnnexB);
if (hevcSupported != available || AdvertisesHevc(playback) != available)
    throw new InvalidDataException("DXGI playback changed the HEVC advertisement.");
Console.WriteLine($"PASS: GPU registration preserves RTMP HEVC availability ({available}).");
NvencInputCheck.Routes();
if (args is ["--nvenc-av1" or "--nvenc-inputs"])
{
    NvencInputCheck.Run(av1: args[0] == "--nvenc-av1");
    return;
}
if (args.Length == 0 || args is ["--mf-host-1080p"]) return;
if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Use --hardware on Windows.");

using var device = new DxgiVideoDevice();
byte[] pixels = new byte[width * height * 3 / 2];
pixels.AsSpan(0, width * height).Fill(80);
pixels.AsSpan(width * height).Fill(128);
var copy = new byte[pixels.Length];
if (args is ["--media-foundation", "h264" or "hevc" or "hlg" or "h264-b-frames" or "hevc-b-frames"])
{
    // A strict selection must never call the native NVENC bridge, even for Main10.
    NativeLibrary.SetDllImportResolver(typeof(CodecCapabilities).Assembly, (name, _, _) => name == "hkvideo_hw"
        ? throw new InvalidOperationException("Unexpected NVENC bridge access.") : IntPtr.Zero);
    bool hlg = args[1] == "hlg";
    var format = args[1] is "h264" or "h264-b-frames" ? codec : VideoStreamCodec.HevcAnnexB;
    if (args[1] is "h264-b-frames" or "hevc-b-frames")
    {
        CheckReordering(device, format, pixels, requireHardwareMft: true);
        return;
    }
    using var output = hlg ? new HlgVideoOutput(width, height, format, VideoCompositorMode.Cpu, "media-foundation", device) : null;
    var selected = output?.Registry ?? CodecCapabilities.CreateHardwareRegistry("media-foundation", format, device);
    using GpuVideoFrame input = hlg ? device.UploadP010(width, height, HlgBlack()) : device.UploadNv12(width, height, pixels);
    using (var hardwareEncoder = selected.CreateEncoder(format, settings))
    {
        if (hardwareEncoder is not IGpuVideoEncoder gpu || !gpu.CanEncode(input))
            throw new InvalidDataException("Media Foundation did not accept the shared DXGI texture.");
        var frames = gpu.EncodeGpu(input, 0, duration);
        if (!frames.Concat(hardwareEncoder.Drain()).Any(frame => frame.Data.Length > 0 && frame.IsKeyFrame != false))
            throw new InvalidDataException("Missing initial Media Foundation picture.");
        if (gpu.CanEncode(input) || hardwareEncoder.Drain().Count != 0)
            throw new InvalidDataException("Media Foundation texture input remained open after drain.");
        Reject<InvalidOperationException>(() => gpu.EncodeGpu(input, duration, duration));
    }
    using var retainedDeviceCheck = device.UploadNv12(width, height, pixels);
    Console.WriteLine($"PASS: Media Foundation {args[1]} hardware encoding on a borrowed device.");
    return;

    static byte[] HlgBlack()
    {
        var data = new byte[width * height * 3];
        var words = MemoryMarshal.Cast<byte, ushort>(data.AsSpan());
        words[..(width * height)].Fill(64 << 6);
        words[(width * height)..].Fill(512 << 6);
        return data;
    }
}
if (args is ["--av1-hlg" or "--hevc-hlg"])
{
    DxgiHlgCheck.RunGpu(device, args[0] == "--hevc-hlg" ? VideoStreamCodec.HevcAnnexB : VideoStreamCodec.Av1);
    return;
}
if (args is ["--av1"])
{
    CheckAv1(device);
    return;
}
if (args is ["--receive"])
{
    // The parent duplicates its handle directly into this child before sending the value via stdin.
    ulong luid = ulong.Parse(Console.ReadLine()!);
    using var handle = new SafeFileHandle((nint)long.Parse(Console.ReadLine()!), ownsHandle: true);
    Reject<NotSupportedException>(() => device.ImportNv12(handle, luid ^ 1, width, height));
    Reject<InvalidDataException>(() => device.ImportNv12(handle, luid, width + 2, height));
    using var image = device.ImportNv12(handle, luid, width, height);
    Reject<TimeoutException>(() => device.ImportNv12(handle, luid, width, height, 0));
    Validate(image);
    return;
}
if (args is ["--hlg-composition"])
{
    CheckHlgComposition(device);
    return;
}
if (args is ["--p010"] or ["--hlg"])
{
    CheckP010(device, settings, args[0] == "--hlg");
    return;
}
if (args is ["--avc-b-frames"] or ["--hevc-b-frames"])
{
    CheckReordering(device, args[0] == "--avc-b-frames" ? codec : VideoStreamCodec.HevcAnnexB, pixels);
    return;
}
if (args is not (["--hardware"] or ["--composition"]))
    throw new ArgumentException("Expected --hardware, --media-foundation h264|hevc|hlg|h264-b-frames|hevc-b-frames, --av1, --av1-hlg, --hevc-hlg, --nvenc-av1, --nvenc-inputs, --composition, --hlg-composition, --p010, --hlg, --avc-b-frames or --hevc-b-frames.");
using var original = device.UploadNv12(width, height, pixels);
using var retained = original.Retain();
original.Dispose();
Reject<ObjectDisposedException>(() => original.Retain());
Validate(retained);
CheckComposition(device, retained, pixels);
PlaybackColorCheck.RunGpu(device);
if (args is ["--composition"]) return;
using (var handle = retained.Export())
{
    var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, RedirectStandardInput = true };
    if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        start.ArgumentList.Add(typeof(Program).Assembly.Location);
    start.ArgumentList.Add("--receive");
    using var child = Process.Start(start)!;
    try
    {
        if (!DuplicateHandle((nint)(-1), handle, child.SafeHandle, out var duplicate, 0, false, 2))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        child.StandardInput.WriteLine(device.AdapterLuid);
        child.StandardInput.WriteLine((long)duplicate);
        child.StandardInput.Close();
        if (!child.WaitForExit(15000) || child.ExitCode != 0) throw new InvalidDataException("DXGI IPC failed.");
    }
    finally { if (!child.HasExited) child.Kill(); }
}
Console.WriteLine("PASS: upload, readback, independent retention and child process DXGI import");

using var compositor = new VulkanDxgiVideoCompositor(device);
foreach (var (w, h) in new[] { (854, 480), (322, 182), (320, 182) })
{
    var pattern = new byte[w * h * 3 / 2];
    new Random(42).NextBytes(pattern);
    using var result = compositor.Compose(w, h, [new(pattern, w, h, 0, 0, w, h)]);
    var readback = new byte[pattern.Length];
    if (result.Width != w || !result.TryCopyTo(readback) || !readback.AsSpan().SequenceEqual(pattern))
        throw new InvalidDataException($"Packed Vulkan DXGI row alignment changed at {w}x{h}.");
}
var factory = new MediaFoundationDxgiEncoderFactory(device);
Reject<NotSupportedException>(() => factory.Create(codec, settings with { MaxBFrames = 1, H264Profile = 66 }));
Reject<NotSupportedException>(() => factory.Create(codec, settings with { MaxBFrames = 17 }));
Reject<ArgumentOutOfRangeException>(() => new MediaFoundationDxgiVideoCodec(device, false, settings with { Width = 641 }));
var registry = new VideoCodecRegistry();
registry.RegisterEncoder(factory);
using var encoder = VideoCodec.CreateEncoder(codec, settings, registry, factory.Identifier);
var direct = (IGpuVideoEncoder)encoder;
using var other = new DxgiVideoDevice();
using var foreign = other.UploadNv12(width, height, pixels);
if (direct.CanEncode(foreign)) throw new InvalidDataException("Wrong device accepted.");
other.Dispose();
Validate(foreign);
Reject<ObjectDisposedException>(() => other.UploadNv12(width, height, pixels));
var header = encoder.ReadSequenceHeader();
var packets = new List<EncodedSample>();
for (int i = 0; i < 30; i++)
{
    using var frame = compositor.Compose(width, height, [new(pixels, width, height, 0, 0, width, height)]);
    if (!direct.CanEncode(frame)) throw new InvalidDataException("Configured texture rejected.");
    packets.AddRange(direct.EncodeGpu(frame, i * duration, duration));
}
packets.AddRange(encoder.Drain());
if (packets.Count == 0) throw new InvalidDataException("Empty hardware output.");
Console.WriteLine("PASS: Vulkan to DXGI to Media Foundation at 640x368");
using var transcode = factory.Create(codec, settings);
int decoded = 0, encoded = 0;
using var decoder = new MediaFoundationDxgiDecoder(device, codec, (frame, time, span) =>
{
    decoded++;
    encoded += ((IGpuVideoEncoder)transcode).EncodeGpu(frame, time.Ticks, span.Ticks).Count;
});
for (int i = 0; i < packets.Count; i++)
{
    var packet = packets[i];
    byte[] data = i == 0 && header is { Length: > 0 } ? [.. header, .. packet.Data] : packet.Data;
    decoder.Push(data, TimeSpan.FromTicks(packet.Timestamp));
}
decoder.Drain();
encoded += transcode.Drain().Count;
if (decoded != 30 || encoded == 0) throw new InvalidDataException($"Unexpected transcode: {decoded}, {encoded}.");
Console.WriteLine("PASS: direct DXGI decode and transcode");
var automatic = new VideoCodecRegistry
{
    SdrPlaybackDevice = device, SdrMaximumRetainedBytes = GpuPlaybackDecoderFactory.DefaultMaximumRetainedBytes
};
foreach (var selection in new[] { automatic, CodecCapabilities.CreateDxgiPlaybackRegistry(device, codec) })
{
    int pictures = 0;
    using var player = selection.CreateDecoder(codec, (frame, _, _) =>
    {
        using var texture = GpuPlaybackDecoderFactory.Retain(new(frame.Pixels, width, height, 0, 0, width, height));
        if (texture is not DxgiNv12Frame image || !image.IsOnDevice(device))
            throw new InvalidDataException("Lost the requested SDR playback device.");
        pictures++;
    });
    for (int i = 0; i < packets.Count; i++)
    {
        var packet = packets[i];
        byte[] data = i == 0 && header is { Length: > 0 } ? [.. header, .. packet.Data] : packet.Data;
        player.Push(data, TimeSpan.FromTicks(packet.Timestamp));
    }
    player.Drain();
    if (pictures != 30) throw new InvalidDataException("Missing H.264 playback pictures.");
}
Console.WriteLine("PASS: automatic and explicit H.264 playback on the shared DXGI device.");

foreach (bool reset in new[] { true, false })
{
    int callbacks = 0;
    MediaFoundationDxgiDecoder? active = null;
    using var lifecycle = active = new MediaFoundationDxgiDecoder(device, codec, (_, _, _) =>
    {
        callbacks++;
        if (reset) active!.Reset();
        else active!.Dispose();
    });
    for (int i = 0; i < packets.Count && callbacks == 0; i++)
    {
        var packet = packets[i];
        byte[] data = i == 0 && header is { Length: > 0 } ? [.. header, .. packet.Data] : packet.Data;
        lifecycle.Push(data, TimeSpan.FromTicks(packet.Timestamp));
    }
    if (callbacks == 0) lifecycle.Drain();
    if (callbacks != 1) throw new InvalidDataException("Unexpected callback after transform release.");
}
Console.WriteLine("PASS: reset and dispose inside DXGI callbacks");

static void CheckHlgComposition(DxgiVideoDevice device)
{
    const int w = 854, h = 480, sw = 326, sh = 182;
    var random = new Random(367);
    var hdr = new byte[w * h * 3];
    var samples = MemoryMarshal.Cast<byte, ushort>(hdr.AsSpan());
    for (int i = 0; i < samples.Length; i++)
        samples[i] = (ushort)(random.Next(64, i < w * h ? 941 : 961) << 6);
    var sdr = new byte[sw * sh * 3 / 2];
    var alpha = new byte[sw * sh];
    random.NextBytes(sdr);
    random.NextBytes(alpha);
    using var first = device.UploadP010(w, h, hdr);
    using var second = device.UploadNv12(sw, sh, sdr);
    using var compositor = VideoCompositor.CreateHlg();
    VideoLayer baseLayer = new(hdr, w, h, 0, 0, w, h) { Format = VideoLayerFormat.P010HlgBt2020 };
    VideoLayer inset = new(sdr, sw, sh, -20, 60, 500, 400, 167, alpha) { CornerRadius = 70.5 };
    VideoLayer top = baseLayer with { X = 710, Y = -46, DrawWidth = 184, DrawHeight = 300, Opacity = 113, CornerRadius = 24 };
    GpuVideoLayer native = new(first, baseLayer);
    if (GpuVideoCapabilities.CanCompose(w, h, [native]) ||
        GpuVideoCapabilities.CanComposeHlg(w, h, [native with { Format = VideoLayerFormat.Nv12Bt601 }]) ||
        GpuVideoCapabilities.CanComposeHlg(w, h, [native with { Alpha = alpha }]))
        throw new InvalidDataException("Invalid D3D11 HLG source accepted.");
    Compare([baseLayer]);
    Compare([baseLayer, top]);
    foreach (var format in new[] { VideoLayerFormat.Nv12Bt601, VideoLayerFormat.Nv12Bt709, VideoLayerFormat.Nv12SrgbBt601 })
        Compare([baseLayer, inset with { Format = format }, top]);
    Console.WriteLine("PASS: D3D11 P010 retention, HDR and masked SDR/HLG blending at 854x480.");

    void Compare(VideoLayer[] layers)
    {
        var inputs = layers.Select(l => new GpuVideoLayer(l.Format == VideoLayerFormat.P010HlgBt2020 ? first : second, l)).ToArray();
        var expected = new byte[hdr.Length];
        P010HlgCompositor.Compose(w, h, layers, expected);
        var actual = new byte[expected.Length];
        using var output = compositor.TryComposeGpu(w, h, inputs);
        if (output is not DxgiP010Frame frame || !frame.IsOnDevice(device) || !frame.TryCopyTo(actual))
            throw new InvalidDataException("Native D3D11 P010 composition unavailable.");
        var a = MemoryMarshal.Cast<byte, ushort>(actual);
        var b = MemoryMarshal.Cast<byte, ushort>(expected);
        for (int i = 0; i < a.Length; i++)
            if ((a[i] & 63) != 0 || Math.Abs(a[i] - b[i]) > (layers.Length == 1 ? 0 : 64))
                throw new InvalidDataException($"P010 sample {i}: expected {b[i] >> 6}, actual {a[i] >> 6}.");
    }
}

static void CheckP010(DxgiVideoDevice device, VideoEncoderSettings settings, bool encode)
{
    var data = new byte[width * height * 3];
    var words = MemoryMarshal.Cast<byte, ushort>(data.AsSpan());
    for (int i = 0; i < words.Length; i++)
        words[i] = (ushort)((i < width * height ? 64 + i % 877 : 512) << 6);
    var before = GpuVideoStatistics.Capture();
    Reject<ArgumentException>(() => device.UploadP010(width, height, data.AsSpan(1)));
    using var input = device.UploadP010(width, height, data);
    using var image = input.Retain();
    input.Dispose();
    Reject<ObjectDisposedException>(() => input.Retain());
    var result = new byte[data.Length];
    if (image.Format != VideoLayerFormat.P010HlgBt2020 || image.ByteCount != data.Length ||
        image.TryCopyTo(result.AsSpan(1)) || !image.TryCopyTo(result) || !result.AsSpan().SequenceEqual(data))
        throw new InvalidDataException("Unexpected P010 readback.");
    using var nv12 = device.UploadNv12(width, height, new byte[data.Length / 2]);
    if (!nv12.TryCopyTo(result)) throw new InvalidDataException("Could not switch staging format.");
    var staged = GpuVideoStatistics.Capture();
    if (staged.FrameUploads - before.FrameUploads != 2 || staged.FrameReadbacks - before.FrameReadbacks != 2 ||
        staged.GpuCopies != before.GpuCopies)
        throw new InvalidDataException("Unexpected DXGI counts for host transfers or rejected buffers.");
    using var handle = image.Export();
    Reject<InvalidDataException>(() => device.ImportNv12(handle, device.AdapterLuid, width, height));
    if (GpuVideoStatistics.Capture().GpuCopies != staged.GpuCopies + 1)
        throw new InvalidDataException("Only export should copy a texture before a valid import.");
    using var imported = device.ImportP010(handle, device.AdapterLuid, width, height);
    if (!imported.TryCopyTo(result) || !result.AsSpan().SequenceEqual(data))
        throw new InvalidDataException("P010 snapshot changed.");
    var after = GpuVideoStatistics.Capture();
    if (after.GpuCopies - staged.GpuCopies != 2 || after.FrameReadbacks - staged.FrameReadbacks != 1 ||
        after.FrameUploads != staged.FrameUploads)
        throw new InvalidDataException("Expected one DXGI copy each for export and import, then one host readback.");
    Console.WriteLine("PASS: P010 upload, mixed staging, retained image and keyed snapshot.");
    if (!encode) return;

    const VideoStreamCodec hevc = VideoStreamCodec.HevcAnnexB;
    var factory = new MediaFoundationHlgEncoderFactory(device);
    using var encoder = factory.Create(hevc, settings);
    var gpu = (IGpuVideoEncoder)encoder;
    if (!gpu.CanEncode(imported) || gpu.CanEncode(nv12)) throw new InvalidDataException("Unexpected HLG input format.");
    var packets = new List<EncodedSample>();
    for (int j = 0; j < 30; j++) packets.AddRange(gpu.EncodeGpu(imported, j * duration, duration));
    packets.AddRange(encoder.Drain());
    if (packets.Count == 0) throw new InvalidDataException("Empty HEVC output.");
    int decoded = 0;
    using var decoder = VideoCodec.CreateGpuDecoder(device, hevc, (frame, time, span) =>
    {
        if (frame is not DxgiP010Frame p010 || !p010.IsOnDevice(device) ||
            span <= TimeSpan.Zero || !frame.TryCopyTo(result))
            throw new InvalidDataException("Unexpected HEVC Main10 texture.");
        decoded++;
    }, hlg: true);
    for (int run = 0; run < 2; run++)
    {
        if (run != 0) decoder.Reset();
        foreach (var packet in packets) decoder.Push(packet.Data, TimeSpan.FromTicks(packet.Timestamp));
        decoder.Drain();
        if (decoded != 30 * (run + 1)) throw new InvalidDataException($"Expected 30 HEVC images per pass, got {decoded}.");
    }
    Console.WriteLine("PASS: P010 DXGI to HEVC Main10 HLG and back, reset and drain.");
}

static void CheckReordering(DxgiVideoDevice device, VideoStreamCodec format, byte[] pixels, bool requireHardwareMft = false)
{
    var settings = new VideoEncoderSettings(width, height, 30, 1_200_000) { MaxBFrames = 2, GopSize = 30 };
    if (format == VideoStreamCodec.H264AnnexB) settings = settings with { H264Profile = 100 };
    var registry = requireHardwareMft
        ? CodecCapabilities.CreateHardwareRegistry("media-foundation", format, device)
        : new VideoCodecRegistry();
    if (!requireHardwareMft) registry.RegisterEncoder(new MediaFoundationDxgiEncoderFactory(device));
    var identifier = requireHardwareMft
        ? CodecCapabilities.GetBFrameEncoder(format, "media-foundation")!.Value.FactoryIdentifier
        : MediaFoundationDxgiEncoderFactory.FactoryIdentifier;
    Reject<NotSupportedException>(() => registry.CreateEncoder(format, settings));
    using var encoder = VideoCodec.CreateEncoder(format, settings, registry, identifier);
    var gpu = (IGpuVideoEncoder)encoder;
    long[] times = Enumerable.Range(0, 48).Select(i => 1234567 + i * duration).ToArray();
    var packets = new List<EncodedSample>();
    for (int i = 0; i < times.Length; i++)
    {
        pixels.AsSpan(0, width * height).Fill((byte)(60 + 2 * i));
        // Mix CPU and texture input on one timeline, including a final partial GOP.
        if (i % 7 == 3) packets.AddRange(encoder.Encode(pixels, times[i], duration));
        else
        {
            using var image = device.UploadNv12(width, height, pixels);
            if (!gpu.CanEncode(image)) throw new InvalidDataException("Expected direct NV12 input.");
            packets.AddRange(gpu.EncodeGpu(image, times[i], duration));
        }
    }
    packets.AddRange(encoder.Drain());
    using var last = device.UploadNv12(width, height, pixels);
    if (gpu.CanEncode(last) || encoder.Drain().Count != 0)
        throw new InvalidDataException("Reordered DXGI encoder remained open after drain.");
    Reject<InvalidOperationException>(() => encoder.Encode(pixels, times[^1] + duration, duration));
    var pts = packets.Select(p => p.Timestamp).ToArray();
    var dts = packets.Where(p => p.DecodeTimestamp.HasValue).Select(p => p.DecodeTimestamp!.Value).ToArray();
    if (!pts.Order().SequenceEqual(times) || pts.SequenceEqual(times) || packets.Any(p => p.Data.Length == 0) ||
        !dts.SequenceEqual(dts.Distinct().Order()))
        throw new InvalidDataException("Expected reordered PTS, increasing optional DTS and complete DXGI drain.");
    Console.WriteLine($"PASS: DXGI {format} B-frames, mixed texture and host input, PTS, DTS and drain.");
}

static void CheckComposition(DxgiVideoDevice device, DxgiNv12Frame background, byte[] pixels)
{
    const int overlayWidth = 326, overlayHeight = 182;
    var source = new byte[overlayWidth * overlayHeight * 3 / 2];
    new Random(929).NextBytes(source);
    using var overlay = device.UploadNv12(overlayWidth, overlayHeight, source);
    GpuVideoLayer full = new(background, 0, 0, width, height);
    GpuVideoLayer top = new(overlay, -70, 18, 450, 380, 193);
    GpuVideoLayer inset = new(overlay, 242, -36, 150, 146, 77);
    var capabilities = GpuVideoCapabilities.Probe(device, width, height, out var diagnostics);
    if (diagnostics.Count != 0 || capabilities.Storage != VideoSurfaceStorage.DxgiTexture || capabilities.MaximumLayers != 128 ||
        !capabilities.SupportsEncoderRoute(VideoStreamCodec.HevcAnnexB) ||
        !capabilities.SupportsHlgEncoderRoute(VideoStreamCodec.HevcAnnexB) ||
        capabilities.SupportsHlgEncoderRoute(VideoStreamCodec.Av1) ||
        !capabilities.SupportsHlgEncoderRoute(VideoStreamCodec.HevcAnnexB, "nvenc") ||
        !capabilities.SupportsHlgEncoderRoute(VideoStreamCodec.HevcAnnexB, "media-foundation") ||
        capabilities.SupportsHlgEncoderRoute(VideoStreamCodec.Av1, "media-foundation") ||
        !capabilities.SupportsEncoderRoute(VideoStreamCodec.H264AnnexB, maxBFrames: 1) ||
        !capabilities.SupportsEncoderRoute(VideoStreamCodec.HevcAnnexB, "media-foundation", 16) ||
        capabilities.SupportsEncoderRoute(VideoStreamCodec.H264AnnexB, maxBFrames: 17) ||
        !capabilities.SupportsEncoderRoute(VideoStreamCodec.HevcAnnexB, "nvenc", 1) ||
        !capabilities.SupportsDecoderRoute(VideoStreamCodec.H264AnnexB) ||
        !capabilities.SupportsMasks || !capabilities.SupportsDecoderRoute(VideoStreamCodec.Av1) ||
        !capabilities.SupportsDecoderRoute(VideoStreamCodec.Av1, "media-foundation") ||
        !capabilities.SupportsDecoderRoute(VideoStreamCodec.Av1, "nvdec") ||
        capabilities.SupportsDecoderRoute(VideoStreamCodec.Vp9, "nvdec") ||
        !GpuVideoCapabilities.CanCompose(width, height, [full, top, inset]) ||
        !DxgiNv12Frame.CanCompose(width, height, [full, top, inset]) ||
        DxgiNv12Frame.CanCompose(width, height, [top with { Y = 3 }]) ||
        DxgiNv12Frame.CanCompose(width, height, [inset with { DrawWidth = 0 }]))
        throw new InvalidDataException("Incorrect D3D11 geometry check.");
    using (var second = new DxgiVideoDevice())
    using (var foreign = second.UploadNv12(overlayWidth, overlayHeight, source))
    {
        if (foreign.IsOnDevice(device) || DxgiNv12Frame.CanCompose(width, height, [full, top with { Frame = foreign }]))
            throw new InvalidDataException("Mixed D3D11 devices accepted.");
        Reject<NotSupportedException>(() => DxgiNv12Frame.Compose(width, height, [full, top with { Frame = foreign }]));
    }
    var closed = new DxgiVideoDevice();
    closed.Dispose();
    if (GpuVideoCapabilities.Probe(closed, width, height, out var errors).Storage != null ||
        errors is not [{ Stage: GpuVideoStage.Upload, Error: ObjectDisposedException }])
        throw new InvalidDataException("Missing disposed D3D11 device diagnostic.");
    var alpha = new byte[overlayWidth * overlayHeight];
    new Random(34).NextBytes(alpha);
    var masked = top with { CornerRadius = 67.5, Alpha = alpha, X = 530 };
    var scaled = full with { DrawWidth = 854, DrawHeight = 480 };
    if (GpuVideoCapabilities.Probe(device, 854, 480).MaximumLayers != 128 ||
        !DxgiNv12Frame.CanCompose(854, 480, [scaled, masked]) ||
        DxgiNv12Frame.CanCompose(853, 480, [scaled]) ||
        DxgiNv12Frame.CanCompose(854, 480, [masked with { Alpha = alpha.AsMemory(1) }]))
        throw new InvalidDataException("Incorrect D3D11 mask or canvas validation.");
    using var wide = DxgiNv12Frame.Compose(854, 480, [scaled, masked, inset with { CornerRadius = 30 }]);
    using var narrow = DxgiNv12Frame.Compose(2, 2, [full]);
    using var composite = DxgiNv12Frame.Compose(width, height, [full, top, inset]);
    using var resized = DxgiNv12Frame.Compose(316, 188, [inset, top]);
    using var blank = DxgiNv12Frame.Compose(width, height, [full with { Opacity = 0 }, inset with { X = int.MinValue }]);
    overlay.Dispose();
    if (DxgiNv12Frame.CanCompose(width, height, [full, top]))
        throw new InvalidDataException("Disposed layer accepted.");
    Compare(wide, [scaled, masked, inset with { CornerRadius = 30 }]);
    Compare(narrow, [full]);
    Compare(composite, [full, top, inset]);
    Compare(resized, [inset, top]);
    Compare(blank, []);
    Console.WriteLine("PASS: D3D11 NV12 blend, even widths, rounded masks, clipping, opacity, scaling, resize, device guards and output lifetime.");

    void Compare(DxgiNv12Frame result, GpuVideoLayer[] layers)
    {
        var cpu = layers.Select(l => new VideoLayer(l.Frame == background ? pixels : source,
            l.Frame.Width, l.Frame.Height, l.X, l.Y, l.DrawWidth, l.DrawHeight, l.Opacity, l.Alpha) { CornerRadius = l.CornerRadius }).ToArray();
        var expected = new byte[result.ByteCount];
        new Nv12Compositor().Compose(result.Width, result.Height, cpu, expected);
        var actual = new byte[expected.Length];
        if (!result.IsOnDevice(device) || !result.TryCopyTo(actual) || !actual.AsSpan().SequenceEqual(expected))
            throw new InvalidDataException("D3D11 blend differed from NV12 CPU output.");
    }
}

void Validate(DxgiNv12Frame frame)
{
    if (frame.TryCopyTo(copy.AsSpan(1)) || !frame.TryCopyTo(copy) || !copy.AsSpan().SequenceEqual(pixels))
        throw new InvalidDataException("NV12 data or extent mismatch.");
}
static void Reject<T>(Action action) where T : Exception
{
    try { action(); }
    catch (T) { return; }
    throw new InvalidDataException($"Expected {typeof(T).Name}.");
}

[DllImport("kernel32.dll", SetLastError = true)]
static extern bool DuplicateHandle(nint sourceProcess, SafeFileHandle source, SafeProcessHandle targetProcess,
    out nint target, uint access, bool inherit, uint options);

static void CheckAv1(DxgiVideoDevice device)
{
    if (!MediaFoundationDxgiDecoder.IsAv1Supported(device))
        throw new NotSupportedException("No synchronous D3D11 AV1 MFT with decoder-provided NV12 output.");

    // A self-contained limited-range AV1 keyframe generated with FFmpeg and libsvtav1:
    // -f lavfi -i color=c=gray:size=640x368:rate=30 -frames:v 1 -pix_fmt yuv420p -c:v libsvtav1 -preset 10 -f obu
    byte[] keyframe = Convert.FromHexString("12000a0c0200000d2627fb7895f20080321810008b0081450820400000030c1ab9a1e9e0356dc47450e8");
    DxgiNv12Frame? retained = null;
    int frames = 0;
    try
    {
        using (var decoder = VideoCodec.CreateGpuDecoder(device, VideoStreamCodec.Av1, (frame, time, period) =>
        {
            if (frame is not DxgiNv12Frame texture || !texture.IsOnDevice(device) ||
                frame.Width != width || frame.Height != height || period <= TimeSpan.Zero)
                throw new InvalidDataException("Unexpected AV1 DXGI frame.");
            retained ??= texture.Retain();
            frames++;
        }))
        {
            for (int pass = 0; pass < 2; pass++)
            {
                if (pass != 0) decoder.Reset();
                decoder.Push(keyframe, TimeSpan.Zero);
                decoder.Drain();
                if (frames != pass + 1) throw new InvalidDataException("Expected one AV1 frame per drain.");
            }
        }
        byte[] pixels = new byte[width * height * 3 / 2];
        if (retained == null || !retained.TryCopyTo(pixels) ||
            pixels.AsSpan(0, width * height).ContainsAnyExceptInRange((byte)124, (byte)128) ||
            pixels.AsSpan(width * height).ContainsAnyExceptInRange((byte)126, (byte)130))
            throw new InvalidDataException("Unexpected retained AV1 picture after decoder disposal.");
    }
    finally { retained?.Dispose(); }
    var automatic = new VideoCodecRegistry
    {
        Av1PlaybackDevice = device, Av1MaximumRetainedBytes = GpuPlaybackDecoderFactory.DefaultMaximumRetainedBytes
    };
    foreach (var registry in new[] { automatic, CodecCapabilities.CreateDxgiPlaybackRegistry(device, VideoStreamCodec.Av1) })
    {
        int pictures = 0;
        using var player = VideoCodec.CreateDecoder(VideoStreamCodec.Av1, (picture, _, _) =>
        {
            var layer = new VideoLayer(picture.Pixels, width, height, 0, 0, width, height);
            using var native = GpuPlaybackDecoderFactory.Retain(layer);
            if (native is not DxgiNv12Frame texture || !texture.IsOnDevice(device))
                throw new InvalidDataException("Playback registry lost the selected AV1 DXGI surface.");
            pictures++;
        }, registry);
        player.Push(keyframe, TimeSpan.Zero);
        player.Drain();
        if (pictures != 1) throw new InvalidDataException("Expected one AV1 playback frame.");
    }
    Console.WriteLine("PASS: AV1 OBU to DXGI NV12, playback registry, reset, drain and post-disposal readback.");
}
