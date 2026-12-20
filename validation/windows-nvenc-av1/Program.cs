using System.Runtime.InteropServices;
using HaishinKit.Codecs;
using HaishinKit.Codecs.MediaFoundation;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Mixer.Video;
using HaishinKit.Streaming;
using static HaishinKit.Streaming.VideoStreamCodec;

bool native = args is ["--native" or "--avc-b-frames" or "--hevc-b-frames" or "--hevc-hlg" or "--av1-hlg", _];
if (!native && args.Length != 0)
    throw new ArgumentException("Usage: [--native|--avc-b-frames|--hevc-b-frames|--hevc-hlg|--av1-hlg path/to/hkvideo_hw.dll]");
var settings = new VideoEncoderSettings(640, 360, 30, 900_000) { GopSize = 12 };
var factory = new MediaFoundationNvencEncoderFactory();
if (factory.Identifier != "media-foundation-nvenc" || !factory.Codecs.SequenceEqual([H264AnnexB, HevcAnnexB]) ||
    factory.IsAvailable(Av1, settings))
    throw new Exception("Unexpected Windows NVENC declaration.");
Reject(() => factory.Create(Vp9, settings));
Reject(() => factory.Create(Av1, settings));
Reject(() => factory.Create(H264AnnexB, settings with { H264Profile = 110 }));
Reject(() => factory.Create(H264AnnexB, settings with { H264Level = 999 }));
Reject(() => factory.Create(H264AnnexB, settings with { MaxBFrames = 5 }));
Reject(() => factory.Create(H264AnnexB, settings with { MaxBFrames = 1, H264Profile = 66 }));
Reject(() => factory.Create(H264AnnexB, settings with { MaxBFrames = 1, GopSize = 2 }));
Reject(() => factory.Create(HevcAnnexB, settings with { MaxBFrames = 5 }));
Reject(() => factory.Create(HevcAnnexB, settings with { MaxBFrames = 1, GopSize = 2 }));
Reject(() => factory.Create(HevcAnnexB, settings with { H264Profile = 100 }));
if (factory.IsAvailable(H264AnnexB, settings with { H264Profile = 100, H264Level = 32 }) != OperatingSystem.IsWindows())
    throw new Exception("Unexpected NVENC AVC overrides.");
var legacy = new VideoCodecRegistry();
legacy.RegisterEncoder(factory);
Reject(() => legacy.CreateEncoder(Av1, settings, factory.Identifier));
if (!OperatingSystem.IsWindows())
{
    Reject(() => factory.Create(H264AnnexB, settings with { MaxBFrames = 1 }));
    Reject(() => factory.Create(HevcAnnexB, settings with { MaxBFrames = 1 }));
    if (native) throw new PlatformNotSupportedException("Use Windows x64 with a supported NVENC device.");
    Console.WriteLine("PASS: Windows NVENC declarations and platform guards. Hardware checks skipped.");
    return;
}

var bridge = native ? NativeLibrary.Load(Path.GetFullPath(args[1])) : IntPtr.Zero;
NativeLibrary.SetDllImportResolver(typeof(MediaFoundationNvencEncoderFactory).Assembly, (name, _, _) =>
{
    if (name != "hkvideo_hw") return IntPtr.Zero;
    return native ? bridge : throw new DllNotFoundException(name);
});
foreach (var codec in new[] { H264AnnexB, HevcAnnexB })
{
    if (native && args[0] != (codec == H264AnnexB ? "--avc-b-frames" : "--hevc-b-frames")) continue;
    var route = CodecCapabilities.GetBFrameEncoder(codec, "nvenc") ?? throw new Exception("Missing NVENC B-frame route.");
    if (route.FactoryIdentifier != factory.Identifier || route.MaxBFrames != 4)
        throw new Exception("Wrong Windows NVENC B-frame capabilities.");
    var reordered = new VideoEncoderSettings(320, 180, 30, 500_000) { GopSize = 12, MaxBFrames = 2 };
    if (codec == H264AnnexB) reordered = reordered with { H264Profile = 100, H264Level = 32 };
    var hardware = CodecCapabilities.CreateHardwareRegistry("nvenc", codec);
    Reject(() => hardware.CreateEncoder(codec, reordered));
    Reject(() => hardware.CreateEncoder(codec, reordered with { MaxBFrames = 5 }, route.FactoryIdentifier));
    var status = CodecCapabilities.ProbeEncoder(codec, reordered, "nvenc");
    if (native)
    {
        if (!status.Available) throw new Exception($"NVENC {codec} B-frame probe failed.", status.Error);
        using var reorderedEncoder = hardware.CreateEncoder(codec, reordered, route.FactoryIdentifier);
        CheckReordering(reorderedEncoder, reordered);
        return;
    }
    if (status.Status != CodecProbeStatus.LibraryMissing || factory.IsAvailable(codec, reordered))
        throw new Exception($"Missing NVENC {codec} bridge was not reported.", status.Error);
    Reject(() => hardware.CreateEncoder(codec, reordered, route.FactoryIdentifier));
    Reject(() => legacy.CreateEncoder(codec, reordered, factory.Identifier));
    Console.WriteLine($"PASS: missing NVENC {codec} bridge fails without Media Foundation fallback.");
}

foreach (var codec in new[] { HevcAnnexB, Av1 })
{
    if (native && args[0] != (codec == Av1 ? "--av1-hlg" : "--hevc-hlg")) continue;
    using var output = new HlgVideoOutput(settings.Width, settings.Height, codec, VideoCompositorMode.Cpu, "nvenc");
    Reject(() => output.Registry.CreateEncoder(codec, settings with { MaxBFrames = 1 }));
    var status = HlgVideoOutput.ProbeEncoder(codec, settings, "nvenc");
    if (!native)
    {
        if (status.Status != CodecProbeStatus.LibraryMissing)
            throw new Exception($"Missing NVENC {codec} HLG bridge was not reported.", status.Error);
        Reject(() => output.Registry.CreateEncoder(codec, settings));
        Console.WriteLine($"PASS: missing NVENC {codec} HLG bridge fails without fallback.");
        continue;
    }
    if (!status.Available) throw new Exception($"NVENC {codec} HLG probe failed.", status.Error);
    using var hlg = output.Registry.CreateEncoder(codec, settings);
    if (codec == Av1 && (hlg.ReadSequenceHeader() is not { Length: > 4 } header || header[0] != 0x81 || (header[2] & 0x40) == 0))
        throw new Exception("Expected an AV1 Main10 configuration record.");
    var p010 = output.Compose([]);
    const long frameDuration = TimeSpan.TicksPerSecond / 30;
    int previousKey = -1;
    for (int i = 0; i < 26; i++)
    {
        if (i == 4) hlg.RequestKeyFrame();
        if (i == 8 && hlg.SetTargetBitrate(700_000) != 700_000) throw new Exception("HLG bitrate change failed.");
        var sample = hlg.Encode(p010, i * frameDuration, frameDuration).Single();
        if (sample.IsKeyFrame == true) previousKey = i;
        if (sample.Timestamp != i * frameDuration || sample.DecodeTimestamp != sample.Timestamp || sample.Data.Length == 0 ||
            (i is 0 or 4 && previousKey != i) || i - previousKey >= settings.GopSize)
            throw new Exception($"Incorrect HLG keyframe or timing at frame {i}.");
    }
    if (hlg.Drain().Count != 0) throw new Exception("Unexpected HLG reordering.");
    Console.WriteLine($"PASS: Windows NVENC {codec} Main10 HLG, forced IDR, bitrate, GOP and P010 timing.");
    return;
}
if (!CodecCapabilities.HardwareEncoders.Contains(("nvenc", Av1)))
    throw new Exception("Missing explicit Windows NVENC AV1 route.");
var registry = CodecCapabilities.CreateHardwareRegistry("nvenc", Av1);
Reject(() => registry.CreateEncoder(Av1, settings with { H264Profile = 100 }));
Reject(() => registry.CreateEncoder(Av1, settings with { Width = 639 }));
Reject(() => registry.CreateEncoder(Av1, settings with { GopSize = 0 }));
var probe = CodecCapabilities.ProbeEncoder(Av1, settings, "nvenc");
if (!native)
{
    if (probe.Status != CodecProbeStatus.LibraryMissing)
        throw new Exception("Missing Windows NVENC bridge was not reported.", probe.Error);
    Reject(() => registry.CreateEncoder(Av1, settings));
    Console.WriteLine("PASS: missing NVENC AV1 bridge fails without software fallback.");
    return;
}
if (!probe.Available) throw new Exception("NVENC AV1 probe failed.", probe.Error);
using var encoder = registry.CreateEncoder(Av1, settings);
var pixels = new byte[settings.Width * settings.Height * 3 / 2];
Array.Fill(pixels, (byte)128);
int lastKey = -1;
for (int i = 0; i < 30; i++)
{
    pixels.AsSpan(0, settings.Width * settings.Height).Fill((byte)(32 + i * 4));
    if (i == 4) encoder.RequestKeyFrame();
    if (i == 8 && encoder.SetTargetBitrate(700_000) != 700_000) throw new Exception("Bitrate change failed.");
    long time = i * TimeSpan.TicksPerSecond / settings.FrameRate;
    var sample = encoder.Encode(pixels, time, TimeSpan.TicksPerSecond / settings.FrameRate).Single();
    if (sample.Timestamp != time || sample.DecodeTimestamp != time || sample.Data.Length == 0)
        throw new Exception("Invalid output or timestamps.");
    if (sample.IsKeyFrame == true)
    {
        lastKey = i;
        _ = Av1Configuration.FromKeyFrame(sample.Data);
    }
    if ((i is 0 or 4 && lastKey != i) || i - lastKey >= settings.GopSize)
        throw new Exception($"Missing requested or periodic keyframe at {i}.");
}
if (encoder.Drain().Count != 0) throw new Exception("Unexpected reordering.");
Console.WriteLine("PASS: NVENC AV1, Enhanced RTMP sequence headers, GOP, forced IDR, bitrate and timing.");

static void CheckReordering(IVideoEncoder encoder, VideoEncoderSettings settings)
{
    var pixels = new byte[settings.Width * settings.Height * 3 / 2];
    Array.Fill(pixels, (byte)128);
    const long duration = TimeSpan.TicksPerSecond / 30;
    long[] times = Enumerable.Range(0, 26).Select(i => 123 + i * duration).ToArray();
    var packets = new List<EncodedSample>();
    for (int i = 0; i < times.Length; i++)
    {
        pixels.AsSpan(0, settings.Width * settings.Height).Fill((byte)(60 + i * 4));
        if (i == 9) encoder.RequestKeyFrame();
        if (i == 16 && encoder.SetTargetBitrate(400_000) != 400_000) throw new Exception("Bitrate change failed.");
        packets.AddRange(encoder.Encode(pixels, times[i], duration));
    }
    packets.AddRange(encoder.Drain());
    var pts = packets.Select(p => p.Timestamp).ToArray();
    if (encoder.Drain().Count != 0 || !pts.Order().SequenceEqual(times) || pts.SequenceEqual(times) ||
        packets.Any(p => p.Data.Length == 0 || p.DecodeTimestamp.HasValue) ||
        packets[0].IsKeyFrame != true || packets.Single(p => p.Timestamp == times[9]).IsKeyFrame != true)
        throw new Exception("Invalid NVENC B-frame ordering, keyframes, timestamps or drain.");
    var data = packets[0].Data;
    if (settings.H264Profile == null)
    {
        if (data.AsSpan().IndexOf(new byte[] { 0, 0, 1, 0x42, 1 }) < 0)
            throw new Exception("Missing HEVC SPS in the first keyframe.");
        Console.WriteLine("PASS: Windows NVENC HEVC, B-frames, PTS, forced IDR, bitrate and drain.");
        return;
    }
    int sps = data.AsSpan().IndexOf(new byte[] { 0, 0, 1, 0x67 });
    if (sps < 0 || sps + 6 >= data.Length || data[sps + 4] != settings.H264Profile || data[sps + 6] != settings.H264Level)
        throw new Exception("Missing or incorrect requested NVENC H.264 profile and level.");
    Console.WriteLine("PASS: Windows NVENC H.264 High 3.2, B-frames, PTS, forced IDR, bitrate and drain.");
}

static void Reject(Func<IVideoEncoder> create)
{
    try { using var unexpected = create(); }
    catch (NotSupportedException) { return; }
    throw new Exception("Unexpected encoder or software fallback.");
}
