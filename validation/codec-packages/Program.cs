using HaishinKit.Codecs;
using HaishinKit.Streaming;
using HaishinKit.Mixer.Graphics;

var video = new VideoCodecRegistry();
var audio = new AudioCodecRegistry();
if (Directory.EnumerateFiles(AppContext.BaseDirectory, "HaishinKit.Streaming*.dll").Any())
    throw new InvalidOperationException("A codec package deployed optional streaming protocols.");
if (typeof(VideoCodec).Assembly.GetReferencedAssemblies().Any(a => a.Name!.StartsWith("HaishinKit.Codecs")) ||
    video.GetCodecs().Contains(VideoStreamCodec.Vp9) || audio.GetCodecs().Contains(AudioStreamCodec.Opus))
    throw new InvalidOperationException("An optional provider leaked into the base SDK.");

static void Reject(Func<IDisposable> create)
{
    try { using var unexpected = create(); }
    catch (NotSupportedException) { return; }
    throw new InvalidOperationException("Unregistered codec was selected.");
}

Reject(() => video.CreateEncoder(VideoStreamCodec.Vp9, new(160, 96, 30, 300000), "libvpx"));
Reject(() => audio.CreateDecoder(AudioStreamCodec.Opus));

#if TEST_All
Action register = SoftwareCodecs.RegisterAll;
#elif TEST_Opus
Action register = OpusCodec.Register;
#elif TEST_Vpx
Action register = VpxCodec.Register;
#elif TEST_OpenH264
Action register = OpenH264Codec.Register;
#elif TEST_FdkAac
Action register = FdkAacCodec.Register;
#elif TEST_Aom
Action register = AomCodec.Register;
#elif TEST_De265
Action register = De265Codec.Register;
#else
Action register = () => { };
#endif
// GPU-capable platforms allow constructing an automatic output before installing Aom.
using var pending = CodecCapabilities.HlgEncoders.Any(route => route.Codec == VideoStreamCodec.Av1)
    ? new HlgVideoOutput(160, 96, VideoStreamCodec.Av1, VideoCompositorMode.Cpu) : null;
Parallel.For(0, 16, _ => register());
if (pending != null && args[0] is "All" or "Aom")
{
    // The Main10 encoder validates GOP size before touching its native library.
    try
    {
        using var unexpected = pending.Registry.CreateEncoder(VideoStreamCodec.Av1, new(160, 96, 30, 300000) { GopSize = 0 });
        throw new InvalidOperationException("Late registration failed to select the HLG encoder.");
    }
    catch (ArgumentOutOfRangeException e) when (e.ParamName == nameof(VideoEncoderSettings.GopSize)) { }
    Reject(() => pending.Registry.CreateEncoder(VideoStreamCodec.Vp9, new(160, 96, 30, 300000)));
}

#if WINDOWS && TEST_Aom
var resolved = new ApplicationException("The AV1 bridge used the package resolver.");
System.Runtime.InteropServices.NativeLibrary.SetDllImportResolver(typeof(AomCodec).Assembly,
    (name, _, _) => name == "hkaom.dll" ? throw resolved : 0);
try
{
    using var unexpected = video.CreateDecoder(VideoStreamCodec.Av1, (_, _, _) => { }, "libaom");
    throw new InvalidOperationException("AV1 bypassed the application resolver.");
}
catch (ApplicationException e) when (ReferenceEquals(e, resolved)) { }
#endif

var providers = Directory.GetFiles(AppContext.BaseDirectory, "HaishinKit.Codecs*.dll")
    .Select(path => Path.GetFileNameWithoutExtension(path)).Order().ToArray();
var expected = args[0] switch
{
    "Base" => Array.Empty<string>(),
    "All" => ["HaishinKit.Codecs", "HaishinKit.Codecs.Aom", "HaishinKit.Codecs.FdkAac",
        "HaishinKit.Codecs.OpenH264", "HaishinKit.Codecs.Opus", "HaishinKit.Codecs.Vpx", "HaishinKit.Codecs.De265"],
    var name => ["HaishinKit.Codecs." + name]
};
if (!providers.SequenceEqual(expected.Order()))
    throw new InvalidOperationException($"Unexpected provider DLLs: {string.Join(", ", providers)}");
bool opus = args[0] is "All" or "Opus", vpx = args[0] is "All" or "Vpx";
if (audio.GetCodecs().Contains(AudioStreamCodec.Opus) != opus ||
    video.GetCodecs().Contains(VideoStreamCodec.Vp8) != vpx || video.GetCodecs().Contains(VideoStreamCodec.Vp9) != vpx ||
    (CodecCapabilities.GetVideoEncoderOptions(VideoStreamCodec.Vp9) != null) != vpx ||
    (CodecCapabilities.GetVideoEncoderOptions(VideoStreamCodec.Av1) != null) != (args[0] is "All" or "Aom") ||
    CodecCapabilities.AacEncoders.Any(f => f.FactoryIdentifier == "fdk-aac") != (args[0] is "All" or "FdkAac") ||
    (CodecCapabilities.GetHlgVideoEncoderOptions(VideoStreamCodec.Av1) != null) != (args[0] is "All" or "Aom"))
    throw new InvalidOperationException("Unexpected provider selection after registration.");
if (CodecCapabilities.GetHlgVideoEncoderOptions(VideoStreamCodec.HevcAnnexB, "x265") != null)
    throw new InvalidOperationException("Unexpected software HEVC HLG encoder.");
if (OperatingSystem.IsLinux())
{
    if (video.GetCodecs().Contains(VideoStreamCodec.HevcAnnexB) != (args[0] is "All" or "De265") ||
        CodecCapabilities.GetVideoEncoderOptions(VideoStreamCodec.HevcAnnexB) != null ||
        CodecCapabilities.GetHlgVideoEncoderOptions(VideoStreamCodec.HevcAnnexB) != null)
        throw new InvalidOperationException("HEVC software support must be decode-only.");
    Reject(() => video.CreateEncoder(VideoStreamCodec.HevcAnnexB, new(160, 96, 30, 300000), "linux-software"));
}
if (!opus && Directory.EnumerateFiles(AppContext.BaseDirectory, "*opus*", SearchOption.AllDirectories).Any())
    throw new InvalidOperationException("An unrelated package deployed libopus.");
if (opus && args.Contains("--native"))
{
    using var encoder = audio.CreateEncoder(AudioStreamCodec.Opus, new());
    using var decoder = audio.CreateDecoder(AudioStreamCodec.Opus);
    var packet = encoder.Encode(new short[encoder.SamplesPerFrame * 2]);
    if (decoder.Decode(packet, out _, out _)?.Length != encoder.SamplesPerFrame * 2)
        throw new InvalidOperationException("Opus round trip failed.");
}
Console.WriteLine($"PASS {args[0]} package selection, registration and isolation");
