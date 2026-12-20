using System.Runtime.InteropServices;
using HaishinKit.Codecs;
using HaishinKit.Codecs.Linux;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Mixer.Video;
using HaishinKit.Streaming;

const VideoStreamCodec hevc = VideoStreamCodec.HevcAnnexB;
var settings = new VideoEncoderSettings(640, 360, 30, 900_000) { GopSize = 12 };
if (args.Any(arg => arg is not ("nvenc" or "vaapi" or "nvenc-av1" or "vaapi-av1" or "--missing")) ||
    args.Contains("--missing") && args.Length != 1)
    throw new ArgumentException("Expected [nvenc] [vaapi] [nvenc-av1] [vaapi-av1] or --missing.");
if (args is ["--missing"])
{
    if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Missing bridge test requires Linux.");
    NativeLibrary.SetDllImportResolver(typeof(VideoCodecRegistry).Assembly, (name, _, _) =>
        name is "hkvideo_hw" or "hkvaapi" ? throw new DllNotFoundException(name) : 0);
}

Reject<ArgumentException>(() => new LinuxHardwareHlgEncoderFactory("x265"));
foreach (string hardware in new[] { "nvenc", "vaapi" })
{
    // The original public hardware factory is HEVC-only. New choices are exposed by HlgVideoOutput.
    var factory = new LinuxHardwareHlgEncoderFactory(hardware);
    if (factory.Identifier != $"{hardware}-hevc-hlg" || !factory.Codecs.SequenceEqual([hevc]) ||
        factory.IsAvailable(hevc, settings) != OperatingSystem.IsLinux() ||
        factory.IsAvailable(VideoStreamCodec.Av1, settings))
        throw new InvalidDataException($"Invalid {hardware} route.");
    Reject<NotSupportedException>(() => factory.Create(VideoStreamCodec.Av1, settings));
    foreach (var invalid in new[] { settings with { Width = 639 }, settings with { Height = 0 },
        settings with { FrameRate = 0 }, settings with { Bitrate = 0 }, settings with { MaxBFrames = 1 },
        settings with { H264Profile = 100 }, settings with { H264Level = 41 }, settings with { GopSize = 0 } })
        Reject<NotSupportedException>(() => factory.Create(hevc, invalid));
    Console.WriteLine($"PASS {hardware} factory, codec and settings guards");
}
foreach (string hardware in new[] { "nvenc", "vaapi" })
foreach (var codec in new[] { hevc, VideoStreamCodec.Av1 })
{
    string option = codec == hevc ? hardware : $"{hardware}-av1";
    if (args is ["--missing"])
    {
        if (HlgVideoOutput.ProbeEncoder(codec, settings, hardware).Status != CodecProbeStatus.LibraryMissing)
            throw new InvalidDataException($"Unexpected {hardware} probe result.");
        using var missing = new HlgVideoOutput(settings.Width, settings.Height, codec, VideoCompositorMode.Cpu, hardware);
        Reject<NotSupportedException>(() => missing.Registry.CreateEncoder(codec, settings));
        Console.WriteLine($"PASS {option} missing bridge rejected without fallback");
        continue;
    }
    if (!args.Contains(option)) continue;
    var probe = HlgVideoOutput.ProbeEncoder(codec, settings, hardware);
    if (!probe.Available) throw new Exception($"Required {hardware} {codec} Main10 HLG unavailable.", probe.Error);
    using var output = new HlgVideoOutput(settings.Width, settings.Height, codec, VideoCompositorMode.Cpu, hardware);
    using var encoder = output.Registry.CreateEncoder(codec, settings);
    if (codec == VideoStreamCodec.Av1 && (encoder.ReadSequenceHeader() is not { Length: > 4 } header ||
        header[0] != 0x81 || (header[2] & 0x40) == 0))
        throw new InvalidDataException("Missing AV1 Main10 configuration.");
    var pixels = output.Compose([]);
    const long duration = TimeSpan.TicksPerSecond / 30;
    Reject<ArgumentException>(() => encoder.Encode(pixels.AsSpan(0, pixels.Length / 2), 0, duration));
    var packets = new List<EncodedSample>();
    for (int i = 0; i < 26; i++)
    {
        if (i == 4 || i == 10) encoder.RequestKeyFrame();
        if (i == 7 && encoder.SetTargetBitrate(700_000) != 700_000)
            throw new InvalidDataException("Incorrect live bitrate.");
        MemoryMarshal.Cast<byte, ushort>(pixels.AsSpan(0, settings.Width * settings.Height * 2))
            .Fill((ushort)((337 + i) << 6));
        packets.AddRange(encoder.Encode(pixels, 123 + i * duration, duration));
    }
    packets.AddRange(encoder.Drain());
    if (encoder.Drain().Count != 0 || packets.Count != 26 ||
        packets.Where((p, i) => p.Timestamp != 123 + i * duration || p.DecodeTimestamp != p.Timestamp ||
            p.Data.Length == 0 || (i is 0 or 4 or 10 && p.IsKeyFrame != true)).Any() ||
        !packets.Skip(11).Take(12).Any(p => p.IsKeyFrame == true))
        throw new InvalidDataException($"Invalid {hardware} {codec} HLG packets, timing, IDR or GOP.");
    Console.WriteLine($"PASS {option} P010, Main10 HLG configuration, bitrate, forced keyframe, GOP, timing and drain");
}

static void Reject<T>(Action call) where T : Exception
{
    try { call(); }
    catch (T) { return; }
    throw new InvalidOperationException($"Expected {typeof(T).Name}.");
}
