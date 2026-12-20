using System.Runtime.InteropServices;
using HaishinKit.Codecs;
using HaishinKit.Streaming;
using static HaishinKit.Streaming.VideoStreamCodec;

var factory = new NvdecVideoDecoderFactory();
if (factory.Identifier != "nvdec" || !factory.Codecs.SequenceEqual([H264AnnexB, HevcAnnexB, Av1]))
    throw new Exception("Unexpected Windows NVDEC declaration.");
foreach (var codec in new[] { Vp8, Vp9 })
{
    if (factory.IsAvailable(codec)) throw new Exception($"Unexpected Windows NVDEC support for {codec}.");
    Reject(() => factory.Create(codec, static (_, _, _) => { }));
}

bool requireAv1 = args is ["--native", _, "--require-av1"];
bool native = args is ["--native", _] || requireAv1;
if (!native && args.Length > 0) throw new ArgumentException("Usage: [--native path/to/hkvideo_hw.dll [--require-av1]]");
if (!OperatingSystem.IsWindows())
{
    if (native) throw new PlatformNotSupportedException("Run --native on Windows x64 with NVDEC.");
    foreach (var codec in factory.Codecs)
    {
        if (factory.IsAvailable(codec)) throw new Exception("Windows NVDEC probed on an unsupported platform.");
        Reject(() => factory.Create(codec, static (_, _, _) => { }));
    }
    Console.WriteLine("PASS: Windows NVDEC declarations and unsupported-platform guards. Native decoding skipped.");
    return;
}

// The default test deterministically hides the bridge even on NVIDIA systems.
var bridge = native ? NativeLibrary.Load(Path.GetFullPath(args[1])) : IntPtr.Zero;
NativeLibrary.SetDllImportResolver(typeof(NvdecVideoDecoderFactory).Assembly, (name, _, _) =>
{
    if (name != "hkvideo_hw") return IntPtr.Zero;
    return native ? bridge : throw new DllNotFoundException(name);
});
foreach (var codec in factory.Codecs)
{
    var registry = CodecCapabilities.CreateHardwareDecoderRegistry("nvdec", codec);
    var probe = CodecCapabilities.ProbeDecoder(codec, "nvdec");
    if (!native)
    {
        if (probe.Status != CodecProbeStatus.LibraryMissing || factory.IsAvailable(codec))
            throw new Exception("Missing NVDEC bridge was not reported.");
        Reject(() => registry.CreateDecoder(codec, static (_, _, _) => { }));
        Console.WriteLine($"PASS: missing NVDEC bridge rejected without fallback for {codec}.");
        continue;
    }
    if (codec == Av1 && !requireAv1 && probe.Status == CodecProbeStatus.Unsupported)
    {
        Reject(() => registry.CreateDecoder(codec, static (_, _, _) => { }));
        Console.WriteLine("SKIP: NVDEC AV1 unavailable on device zero. Use --require-av1 to require it.");
        continue;
    }
    if (!probe.Available) throw new Exception($"NVDEC probe failed for {codec}.", probe.Error);

    // Black 320x180 limited-range IDRs (Annex B) or a raw AV1 temporal unit
    // including the sequence header. No encoder or container parser required.
    var picture = Convert.FromBase64String(codec switch
    {
        H264AnnexB => "AAAAAWdkAAys2UFBn58BEAAAAwAQAAADAyDxQplgAAAAAWjq48siwAAAAWWIhAAr//72c3wKa22wlS4Fdvdmo+XQkuX7EGD60AAYp0EnPV83dyooAkIAAFJDysNBIaU4jq8=",
        HevcAnnexB => "AAAAAUABDAH//wFgAAADAJAAAAMAAAMAPJWYCQAAAAFCAQEBYAAAAwCQAAADAAADADygCggLn3llZpJMrwFoCAAAAwAIAAADAMhAAAAAAUQBwXK0YkAAAAEoAa8dZXog9wFb//JO/scAH9EylBWj6qlxygUYgSe6oJMAAAMANgAAG4AAAAMAAAMAC0g=",
        Av1 => "EgAKDgIAAAVh5/ZjV8yBAQCCMhcQAIgAgMMEEEAAAgCVzm33fHeJXOJ+gA==",
        _ => throw new NotSupportedException()
    });
    int frames = 0;
    var timestamp = TimeSpan.FromTicks(10_000_000_123);
    using var decoder = VideoCodec.CreateDecoder(codec, (frame, pts, duration) =>
    {
        const int area = 320 * 180;
        var pixels = frame.Pixels.Span;
        if (frame.Width != 320 || frame.Height != 180 || pixels.Length != area * 3 / 2 ||
            Math.Abs(pixels[area - 1] - 16) > 4 || Math.Abs(pixels[area] - 128) > 4 ||
            pts != timestamp || duration <= TimeSpan.Zero)
            throw new Exception($"Unexpected {codec} NV12 output or timestamp.");
        frames++;
    }, registry);
    for (int pass = 0; pass < 2; ++pass)
    {
        if (pass != 0) decoder.Reset();
        timestamp += TimeSpan.FromSeconds(1);
        decoder.Push(picture, timestamp);
        decoder.Drain();
        decoder.Drain();
        if (frames != pass + 1) throw new Exception($"Unexpected {codec} frame count after drain.");
    }
    Console.WriteLine($"PASS: NVDEC {codec} decode, display crop, PTS, reset and drain.");
}

static void Reject(Func<IVideoDecoder> open)
{
    try { using var unexpected = open(); }
    catch (NotSupportedException) { return; }
    throw new Exception("Unexpected decoder or software fallback.");
}
