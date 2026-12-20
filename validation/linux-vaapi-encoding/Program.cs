using System.Runtime.InteropServices;
using HaishinKit.Codecs;
using HaishinKit.Codecs.Linux;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Mixer.Video;
using static HaishinKit.Streaming.VideoStreamCodec;

if (args.Any(a => a is not ("--hevc-b" or "--av1" or "--av1-hlg" or "--missing")) ||
    args.Contains("--missing") && args.Length != 1)
    throw new ArgumentException("Expected [--hevc-b] [--av1] [--av1-hlg] or --missing.");
var settings = new VideoEncoderSettings(640, 360, 30, 900_000) { GopSize = 12 };
var reordered = settings with { MaxBFrames = 2 };
var factory = new LinuxHardwareVideoEncoderFactory("vaapi");
Check(factory.Codecs.Contains(Av1) && factory.Codecs.Contains(HevcAnnexB), "Missing VA-API route.");
Check(!factory.IsAvailable(Av1, reordered) && !factory.IsAvailable(Av1, settings with { H264Level = 31 }) &&
    !factory.IsAvailable(HevcAnnexB, reordered with { H264Profile = 100 }) &&
    !factory.IsAvailable(HevcAnnexB, reordered with { MaxBFrames = 17 }) &&
    !factory.IsAvailable(HevcAnnexB, reordered with { GopSize = 2 }), "Invalid settings accepted.");
Console.WriteLine("PASS: VA-API AV1 and HEVC declarations and invalid settings.");
if (args.Length == 0) return;
if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Run VA-API checks on Linux.");
Check(CodecCapabilities.GetBFrameEncoder(HevcAnnexB, "vaapi") is ("vaapi", 16) &&
    CodecCapabilities.GetBFrameEncoder(Av1, "vaapi") == null, "Incorrect VA-API reorder limits.");
if (args is ["--missing"])
{
    NativeLibrary.SetDllImportResolver(typeof(VideoCodecRegistry).Assembly, (name, _, _) =>
        name == "hkvaapi" ? throw new DllNotFoundException(name) : 0);
    Check(CodecCapabilities.ProbeEncoder(HevcAnnexB, reordered, "vaapi").Status == CodecProbeStatus.LibraryMissing &&
        CodecCapabilities.ProbeEncoder(Av1, settings, "vaapi").Status == CodecProbeStatus.LibraryMissing &&
        HlgVideoOutput.ProbeEncoder(Av1, settings, "vaapi").Status == CodecProbeStatus.LibraryMissing,
        "Missing VA-API bridge must not silently switch providers.");
    Console.WriteLine("PASS: missing VA-API bridge rejected.");
    return;
}
foreach (string option in args)
{
    bool hevc = option == "--hevc-b", hlg = option == "--av1-hlg";
    var codec = hevc ? HevcAnnexB : Av1;
    using var output = hlg ? new HlgVideoOutput(settings.Width, settings.Height, codec, VideoCompositorMode.Cpu, "vaapi") : null;
    var registry = output?.Registry ?? CodecCapabilities.CreateHardwareRegistry("vaapi", codec);
    using var encoder = registry.CreateEncoder(codec, hevc ? reordered : settings, hevc ? "vaapi" : null);
    if (hlg) Check(encoder.ReadSequenceHeader() is { Length: > 4 } config &&
        config[0] == 0x81 && (config[2] & 0x40) != 0, "Missing Main10 av1C.");
    int size = settings.Width * settings.Height;
    var pixels = output?.Compose([]) ?? new byte[size * 3 / 2];
    if (!hlg) pixels.AsSpan(size).Fill(128);
    var packets = new List<EncodedSample>();
    long duration = TimeSpan.TicksPerSecond / settings.FrameRate;
    long[] times = Enumerable.Range(0, 28).Select(i => 123 + i * duration).ToArray();
    for (int i = 0; i < times.Length; i++)
    {
        if (i is 6 or 19) encoder.RequestKeyFrame();
        if (i == 10 && codec == Av1)
        {
            // A driver can raise the AV1 level at 4 Mbps. If rejected, the original session must keep sending.
            try { Check(encoder.SetTargetBitrate(4_000_000) == 4_000_000, "Incorrect target bitrate."); }
            catch (NotSupportedException) { Console.WriteLine("Rejected incompatible AV1 rate change."); }
        }
        if (i == 14) Check(encoder.SetTargetBitrate(700_000) == 700_000, "Bitrate update failed.");
        if (hlg) MemoryMarshal.Cast<byte, ushort>(pixels.AsSpan(0, 2 * size)).Fill((ushort)((320 + i) << 6));
        else pixels.AsSpan(0, size).Fill((byte)(80 + i));
        packets.AddRange(encoder.Encode(pixels, times[i], duration));
    }
    packets.AddRange(encoder.Drain());
    Check(encoder.Drain().Count == 0 && packets.Select(p => p.Timestamp).Order().SequenceEqual(times), "Invalid PTS or drain.");
    Check(packets.Select(p => p.Timestamp).SequenceEqual(times) != hevc &&
        packets.All(p => p.Data.Length > 0 && p.DecodeTimestamp == (hevc ? (long?)null : p.Timestamp)),
        "Incorrect frame reordering or DTS.");
    foreach (int i in new[] { 0, 6, 19 })
        Check(packets.Single(p => p.Timestamp == times[i]).IsKeyFrame == true, "Missing keyframe.");
    Console.WriteLine($"PASS: {option} VA-API output, timing, bitrate change, forced keyframes and drain.");
}

static void Check(bool ok, string error)
{
    if (!ok) throw new InvalidDataException(error);
}
