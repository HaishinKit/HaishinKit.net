using System.Runtime.InteropServices;
using HaishinKit.Codecs;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Streaming;
using HaishinKit.Streaming.WebRtc;
using static HaishinKit.Codecs.CodecCapabilities;
using static HaishinKit.Streaming.VideoStreamCodec;

var settings = new VideoEncoderSettings(1280, 720, 30, 1_800_000) { GopSize = 60 };
if (args is ["--vt-provider-failure"])
{
    if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("Run on macOS with libhkvt.");
    // NativeLibrary.TryLoad can find the bridge even when a host's P/Invoke resolver fails.
    var assembly = typeof(CodecCapabilities).Assembly;
    if (!NativeLibrary.TryLoad("hkvt", assembly, null, out var bridge))
        throw new IOException("Place libhkvt on the library path.");
    NativeLibrary.Free(bridge);
    NativeLibrary.SetDllImportResolver(assembly, (name, _, _) => name == "hkvt"
        ? throw new DllNotFoundException("Test resolver rejected the bridge.") : IntPtr.Zero);
    var providers = ProbeVideoProviders(settings);
    if (providers.Single(row => row.Codec == Av1 && row.Backend == null && row.Decoder != null)
        is not { Provider: "VideoToolbox", Mode: CodecProviderMode.Auto, Decoder.Status: CodecProbeStatus.LibraryMissing }
        || !providers.Any(row => row.Codec == Vp9 && row.Decoder != null))
        throw new IOException("A bridge failure must be isolated to the affected providers.");
    var hlg = ProbeHlgVideoProviders(settings, includeDecoders: true);
    var av1 = hlg.Single(row => row.Codec == Av1 && row.Backend == null && row.Decoder != null);
    if (!(HaishinKit.Codecs.Aom.AomHlgDecoder.Available
        ? av1 is { Provider: "libaom", Mode: CodecProviderMode.Software, Decoder.Available: true }
        : av1 is { Provider: "VideoToolbox", Mode: CodecProviderMode.Auto, Decoder.Status: CodecProbeStatus.LibraryMissing })
        || !hlg.Any(row => row.Codec == Av1 && row.Backend == "video-toolbox" && row.Decoder?.Status == CodecProbeStatus.LibraryMissing)
        || !hlg.Any(row => row.Codec == HevcAnnexB && row.Decoder != null))
        throw new IOException("A bridge failure must be isolated to the affected HLG providers.");
    Console.WriteLine("PASS: independent SDR and HLG results after VideoToolbox AV1 resolver failure.");
    return;
}
if (args is ["--whip", var hardware])
{
    Require(ProbeWhipH264Encoder(settings, hardware));
    var header = WhipStreamSession.ReadH264Configuration(settings, CreateHardwareRegistry(hardware, H264AnnexB));
    Console.WriteLine($"PASS: WHIP {hardware} profile-level-id={Convert.ToHexString(header, 5, 3)}");
    return;
}
if (args is ["--vt-roundtrip"])
{
    foreach (var codec in new[] { H264AnnexB, HevcAnnexB })
    {
        const string vt = "video-toolbox";
        Require(ProbeEncoder(codec, settings, vt));
        Require(ProbeDecoder(codec, vt));
        using var enc = CreateHardwareRegistry(vt, codec).CreateEncoder(codec, settings);
        int received = 0;
        using var dec = CreateHardwareDecoderRegistry(vt, codec).CreateDecoder(codec, (frame, _, _) =>
        {
            if (frame.Width != settings.Width || frame.Height != settings.Height) throw new IOException("Wrong frame size.");
            received++;
        });
        var pixels = new byte[settings.Width * settings.Height * 3 / 2];
        for (int i = 0; i < 6; i++)
            foreach (var packet in enc.Encode(pixels, i * 333333, 333333))
                dec.Push(packet.Data, TimeSpan.FromTicks(packet.Timestamp));
        foreach (var packet in enc.Drain()) dec.Push(packet.Data, TimeSpan.FromTicks(packet.Timestamp));
        dec.Drain();
        if (received != 6) throw new IOException($"Missing {codec} hardware frames: {received}.");
        Console.WriteLine($"PASS: VideoToolbox {codec} hardware roundtrip.");
    }
    return;
}
if (args is ["--aac"])
{
    var route = GetAacEncoderOptions(48_000) ?? throw new IOException("Missing AAC encoder.");
    var probes = route.ProbeBitrates(48_000, 2, [96_000, 128_000, 160_000, 192_000, 128_000]);
    if (probes.Count != 4) throw new IOException("Expected four distinct AAC bitrate results.");
    foreach (var (bitrate, result) in probes)
    {
        var registryResult = ProbeEncoder(AudioStreamCodec.AacRaw, new AudioEncoderSettings(Bitrate: bitrate));
        if (registryResult.Status != result.Status) throw new IOException("AAC provider and registry probes disagree.");
        Console.WriteLine($"{route.Provider} 48 kHz stereo {bitrate} bps {result.Status}");
    }
    Require(probes[128_000]);
    if (AacEncoders.SingleOrDefault(r => r.IsFallback) is { } optional)
    {
        var high = optional.ProbeBitrates(96_000, 2, [128_000])[128_000];
        if (high.Status != ProbeEncoder(AudioStreamCodec.AacRaw, new AudioEncoderSettings(96_000)).Status)
            throw new IOException("Optional AAC provider and registry probes disagree.");
        Console.WriteLine($"{optional.Provider} 96 kHz stereo 128000 bps {high.Status}");
    }
    return;
}
if (args is ["--native"])
{
    foreach (var codec in new[] { H264AnnexB, HevcAnnexB })
    {
        if (OperatingSystem.IsLinux() && codec == HevcAnnexB)
        {
            if (ProbeEncoder(codec, settings).Available)
                throw new IOException("Unexpected Linux HEVC software encoder.");
        }
        else Require(ProbeEncoder(codec, settings));
        Require(ProbeDecoder(codec));
    }
    foreach (var codec in new[] { AudioStreamCodec.AacRaw, AudioStreamCodec.Opus })
    {
        Require(ProbeEncoder(codec, new AudioEncoderSettings()));
        Require(ProbeDecoder(codec));
    }
    Console.WriteLine("PASS: Standard H.264, HEVC, AAC and Opus routes, including decode-only Linux HEVC.");
    return;
}
if (args is ["--gpu", var requested, var format])
{
    var codec = Enum.Parse<VideoStreamCodec>(format);
    Require(ProbeEncoder(codec, settings, requested));
    Console.WriteLine($"PASS: {requested} {codec} produced a compressed picture.");
    return;
}
if (args is ["--gpu-decode", var decoderBackend, var decoderFormat])
{
    var codec = Enum.Parse<VideoStreamCodec>(decoderFormat);
    Require(ProbeDecoder(codec, decoderBackend));
    Console.WriteLine($"PASS: {decoderBackend} {codec} hardware decoder initialization.");
    return;
}
if (args is ["--providers"])
{
    CheckProviders(settings);
    return;
}
if (args is ["--unavailable"])
{
    if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
        throw new PlatformNotSupportedException("Run this fixture on Windows or Linux.");
    // Exercise the real SDK factories in an isolated process, even on a GPU-equipped machine.
    NativeLibrary.SetDllImportResolver(typeof(CodecCapabilities).Assembly, (name, _, _) =>
    {
        if (name is "hkvideo_hw" or "hkvaapi" or "hkvulkanvideo" or "hkvulkanav1") throw new DllNotFoundException(name);
        if (name is "mfplat.dll") throw new UnauthorizedAccessException("Media Foundation unavailable.");
        return IntPtr.Zero;
    });
    static bool Denied(CodecProbeResult probe) => probe.Status == CodecProbeStatus.InitializationFailed &&
        probe.Error?.GetBaseException() is UnauthorizedAccessException;

    var hlgProviders = ProbeHlgDecoderProviders();
    if (hlgProviders.Count != HlgHardwareDecoders.Count || HlgHardwareDecoders.Any(route =>
        !hlgProviders.Any(p => p.Backend == route.Backend && p.Codec == route.Codec &&
            p.Provider == HardwareProviderName(route.Backend) && p.Mode == CodecProviderMode.Hardware &&
            p.Encoder == null && (route.Backend == "media-foundation"
                ? p.Decoder?.Status == CodecProbeStatus.InitializationFailed &&
                    p.Decoder.Error?.GetBaseException() is UnauthorizedAccessException
                : p.Decoder?.Status == CodecProbeStatus.LibraryMissing))))
        throw new IOException("Missing HLG decoder was not reported correctly.");
    foreach (var (backend, codec) in HardwareDecoders)
    {
        var probe = ProbeDecoder(codec, backend);
        // This fixture denies access to mfplat.dll but removes the other bridges.
        if (backend == "media-foundation")
        {
            if (!Denied(probe))
                throw new IOException($"Media Foundation {codec} access denial was not reported correctly.", probe.Error);
        }
        else if (probe.Status != CodecProbeStatus.LibraryMissing)
            throw new IOException($"Missing decoder was not reported: {backend}/{codec}", probe.Error);
    }
    foreach (var (backend, codec) in HardwareEncoders)
    {
        if (backend is "nvenc" or "vaapi" && codec != Av1 &&
            ProbeEncoder(codec, settings with { MaxBFrames = 2 }, backend).Status != CodecProbeStatus.LibraryMissing)
            throw new IOException($"Missing B-frame bridge was not reported: {backend}/{codec}");
        if (OperatingSystem.IsWindows() && backend == "nvenc" && codec != Av1) continue;
        var missing = ProbeEncoder(codec, settings, backend);
        if (backend == "media-foundation")
        {
            var reordered = ProbeEncoder(codec, settings with { MaxBFrames = 2 }, backend);
            if (!Denied(missing) || !Denied(reordered) ||
                codec == HevcAnnexB && !Denied(HlgVideoOutput.ProbeEncoder(codec, settings, backend)))
                throw new IOException($"Media Foundation {codec} must surface the original access denial.", missing.Error);
            continue;
        }
        if (missing.Status != CodecProbeStatus.LibraryMissing)
            throw new IOException($"Expected missing bridge for {backend}/{codec}, got {missing.Status}.", missing.Error);
    }
    if (OperatingSystem.IsLinux())
    {
        foreach (var (profile, maxRate) in new (int?, int)[] { (null, 64000), (66, 64000), (77, 64000), (100, 80000) })
        {
            var avc10 = new VideoEncoderSettings(176, 144, 15, maxRate) { H264Level = 10, H264Profile = profile };
            if (ProbeEncoder(H264AnnexB, avc10, "vaapi").Status != CodecProbeStatus.LibraryMissing ||
                ProbeEncoder(H264AnnexB, avc10 with { Bitrate = maxRate + 1 }, "vaapi").Status != CodecProbeStatus.Unsupported)
                throw new IOException($"VA-API H.264 bitrate cap failed for profile {profile}.");
        }
        var avc32 = settings with { H264Level = 32, FrameRate = 60 };
        if (ProbeEncoder(H264AnnexB, avc32, "vaapi").Status != CodecProbeStatus.LibraryMissing ||
            ProbeEncoder(H264AnnexB, avc32 with { FrameRate = 61 }, "vaapi").Status != CodecProbeStatus.Unsupported ||
            ProbeEncoder(H264AnnexB, avc32 with { Width = 1920, Height = 1080, FrameRate = 15 }, "vaapi").Status != CodecProbeStatus.Unsupported)
            throw new IOException("VA-API H.264 level 3.2 geometry or macroblock rate check failed.");
    }
    if (OperatingSystem.IsWindows())
    {
        await using var input = new HaishinKit.Streaming.Rtmp.RtmpInput { HlgPlayback = true };
        if (input.ProbeHlgHevcDecoder()) throw new IOException("Unexpected HEVC HLG support.");
        _ = input.ProbeHlgAv1Decoder();
    }
    Console.WriteLine("PASS: missing GPU bridge classification and independent decoder probes.");
    return;
}
if (args.Length != 0) throw new ArgumentException("Expected --native, --providers, --unavailable, --vt-provider-failure, --vt-roundtrip or --gpu/--gpu-decode <backend> <VideoStreamCodec>.");

CheckRouteOrder(settings);
FirstPictureCheck.Run();
if (ProbeDecoder(H264AnnexB, "vulkan").Status != CodecProbeStatus.Unsupported ||
    ProbeDecoder(Av1, "unknown") is not { Status: CodecProbeStatus.Unsupported, Error: PlatformNotSupportedException })
    throw new InvalidDataException("Unexpected GPU decoder choices.");
foreach (var backend in HardwareDecoders.Select(route => route.Backend).Distinct())
    if (ProbeDecoder(Vp9, backend).Error?.GetType() != typeof(NotSupportedException))
        throw new IOException($"Expected an unsupported codec on the defined {backend} backend.");
foreach (var (backend, codec) in HardwareDecoders)
{
    string expected = backend switch
    {
        "media-foundation" => "gpu-playback",
        "vulkan" => "vulkan-av1",
        "video-toolbox" => "video-toolbox-hardware",
        _ => backend
    };
    var selected = CreateHardwareDecoderRegistry(backend, codec).Factories.Single();
    if (selected.Identifier != expected || !selected.Codecs.SetEquals([codec]))
        throw new IOException($"Incorrect default SDR decoder for {backend}/{codec}.");
    var playback = CreateHardwareDecoderRegistry(backend, codec, 1).Factories.Single();
#if !WINDOWS
    if (backend == "vaapi" || backend == "video-toolbox" && AppleVideoFrame.IsSupported) expected = "gpu-playback";
#endif
    if (playback.Identifier != expected || !playback.Codecs.SetEquals([codec]))
        throw new IOException($"Incorrect retained SDR decoder for {backend}/{codec}.");
}
if (ProbeHlgDecoder(H264AnnexB, "nvdec").Status != CodecProbeStatus.Unsupported ||
    ProbeHlgDecoder(HevcAnnexB, "vulkan").Status != CodecProbeStatus.Unsupported)
    throw new InvalidDataException("Unexpected HLG hardware decoder choices.");
foreach (var (backend, codec) in HlgHardwareDecoders)
    if (CreateHlgDecoderRegistry(backend, codec).Factories.Count != 0)
        throw new IOException("An HLG decoder must not participate in SDR selection.");

// A GPU may emit the SPS and PPS separately and buffer the first IDR until drain.
{
    var source = new TestFactory { IncludePps = true };
    var registry = new VideoCodecRegistry();
    registry.RegisterEncoder(source);
    var header = WhipStreamSession.ReadH264Configuration(settings, registry, source.Identifier);
    if (!header.SequenceEqual(new byte[] { 0, 0, 0, 1, 0x67, 100, 0, 41, 0x80, 0, 0, 0, 1, 0x68, 0x80 }) ||
        source.Settings != settings || source.Closed != 1)
        throw new IOException("WHIP did not isolate the GPU parameter sets.");
    source.IncludePps = false;
    foreach (var phase in new[] { 1, 2 })
    {
        source.HeaderPhase = phase;
        var delayed = WhipStreamSession.ReadH264Configuration(settings, registry, source.Identifier);
        if (!delayed.SequenceEqual(header)) throw new IOException("WHIP missed a delayed output type change.");
    }
    source.HeaderPhase = 0;
    foreach (var invalid in new[] { settings, settings with { MaxBFrames = 1 } })
    {
        try { WhipStreamSession.ReadH264Configuration(invalid, registry, source.Identifier); }
        catch (NotSupportedException) { continue; }
        throw new IOException("WHIP accepted missing PPS or B-frames.");
    }
    if (source.Closed != 4 || ProbeWhipH264Encoder(settings, "unknown").Status != CodecProbeStatus.Unsupported)
        throw new IOException("WHIP did not reject an invalid route or leaked a probe.");
}

var avc = GetVideoEncoderOptions(H264AnnexB);
var hevc = GetVideoEncoderOptions(HevcAnnexB);
if (OperatingSystem.IsLinux())
{
    var automatic = GetPublishingEncoderOptions(H264AnnexB);
    foreach (uint level in new uint[] { 60, 61, 62 })
    {
        var high = settings with { H264Level = level };
        if (automatic is not { MaxBFrames: 0 } || !automatic.SupportsOverrides(high) ||
            !GetPublishingHardware(H264AnnexB, high).Contains("nvenc") || avc?.SupportsOverrides(high) != false)
            throw new InvalidDataException($"Inconsistent automatic H.264 level {level}.");
    }
    foreach (bool hlg in new[] { false, true })
        if (GetPublishingEncoderOptions(HevcAnnexB, hlg) is not
                { SupportsLiveBitrate: true, SupportsKeyFrameRequest: true, MaxBFrames: 0 } ||
            !GetPublishingHardware(HevcAnnexB, settings, hlg).Any())
            throw new InvalidDataException("Automatic GPU HEVC publishing is unavailable.");
}
if (avc is not { SupportsH264Profile: true, SupportsH264Level: true, FixedGopSeconds: null } ||
    !avc.SupportsOverrides(settings with { H264Profile = 100, H264Level = 32 }) ||
    avc.SupportsOverrides(settings with { H264Profile = 66, MaxBFrames = 1 }) ||
    avc.SupportsOverrides(settings with { H264Profile = 110 }) ||
    avc.MaxBFrames != (OperatingSystem.IsLinux() ? 0 : 16) ||
    (OperatingSystem.IsLinux() ? hevc != null : hevc is not { SupportsH264Profile: false, SupportsH264Level: false, MaxBFrames: 16 } ||
    !hevc.SupportsOverrides(settings with { MaxBFrames = 16 }) ||
    hevc.SupportsOverrides(settings with { MaxBFrames = 17 }) ||
    hevc.SupportsOverrides(settings with { H264Level = 32 })) ||
    GetVideoEncoderOptions((VideoStreamCodec)999) != null ||
    ProbeEncoder(Vp9, settings with { H264Level = 32 }).Status != CodecProbeStatus.Unsupported)
    throw new InvalidDataException("Incorrect standard encoder controls.");
foreach (var codec in new[] { Vp8, Vp9 })
{
    var options = GetVideoEncoderOptions(codec);
    if (options is not { FixedGopSeconds: 2, MaxBFrames: 0, SupportsLiveBitrate: true } ||
        !options.SupportsOverrides(settings) || options.SupportsOverrides(settings with { GopSize = 30 }))
        throw new InvalidDataException($"Incorrect fixed GOP for {codec}.");
}
foreach (var (backend, codec) in HardwareEncoders)
{
    var options = GetVideoEncoderOptions(codec, backend);
    bool profiles = backend is "video-toolbox" or "nvenc" or "vaapi" or "media-foundation" && codec == H264AnnexB;
    (string FactoryIdentifier, int MaxBFrames)? reorder = codec is H264AnnexB or HevcAnnexB ? backend switch
    {
        "video-toolbox" or "media-foundation" => (backend + "-hardware", 16),
        "vaapi" => ("vaapi", 16),
        "nvenc" => (OperatingSystem.IsWindows() ? "media-foundation-nvenc" : "nvenc", 4),
        _ => null
    } : null;
    int maxB = reorder?.MaxBFrames ?? 0;
    if (GetBFrameEncoder(codec, backend) != reorder ||
        options is not { FixedGopSeconds: null, SupportsLiveBitrate: true, SupportsKeyFrameRequest: true } ||
        options.SupportsH264Profile != profiles || options.SupportsH264Level != profiles ||
        options.SupportsOverrides(settings with { H264Profile = 77, H264Level = 32 }) != profiles ||
        options.MaxBFrames != maxB ||
        (maxB > 0 && (!options.SupportsOverrides(settings with { MaxBFrames = maxB }) ||
            options.SupportsOverrides(settings with { MaxBFrames = maxB + 1 }) ||
            backend is "nvenc" or "vaapi" && options.SupportsOverrides(settings with { MaxBFrames = 1, GopSize = 2 }))) ||
        (backend == "vulkan" && codec == H264AnnexB && (options.FixedH264Profile != 100 ||
            !options.SupportsOverrides(settings with { H264Profile = 100 }) ||
            options.SupportsOverrides(settings with { H264Profile = 77 }))))
        throw new InvalidDataException($"Incorrect controls for {backend}/{codec}.");
}
Console.WriteLine("PASS: built-in SDR options, B-frame limits, AVC overrides and fixed GOP.");

if (GetAacEncoderOptions(12_345) != null ||
    !AacEncoders.SelectMany(route => route.SampleRates).Order().SequenceEqual(AudioCodec.AacSampleRates.Order()))
    throw new InvalidDataException("AAC routes must partition the indexed rates.");
foreach (var rate in AudioCodec.AacSampleRates)
{
    var route = GetAacEncoderOptions(rate)!;
    var expectedFactory = OperatingSystem.IsWindows() && rate is 44_100 or 48_000 ? "media-foundation-aac"
        : OperatingSystem.IsMacOS() && rate <= 48_000 ? "av-audio-converter" : "fdk-aac";
    if (route.FactoryIdentifier != expectedFactory || !route.ChannelCounts.SequenceEqual([1, 2]) ||
        route.IsFallback != (expectedFactory == "fdk-aac" && !OperatingSystem.IsLinux()) ||
        !route.Supports(new(rate, 1, 64_000)) || route.Supports(new(rate, 3)) || route.Supports(new(rate, 1, 0)) ||
        route.Supports(new(rate, 2, 64_000)) == (expectedFactory == "media-foundation-aac") ||
        route.ProbeBitrates(rate, 3, [128_000])[128_000].Status != CodecProbeStatus.Unsupported ||
        AacEncoders.Any(other => other != route && other.Supports(new(rate))))
        throw new InvalidDataException($"Unexpected AAC factory constraints at {rate} Hz.");
}
Console.WriteLine("PASS: built-in AAC routes, channels, bitrate constraints and fallback selection.");

var fake = new TestFactory();
VideoCodecRegistry.Shared.RegisterEncoder(fake);
VideoCodecRegistry.Shared.Register(fake);
Require(ProbeEncoder(H264AnnexB, settings));
Require(ProbeDecoder(H264AnnexB));
if (fake.Closed != 2 || fake.Settings != settings) throw new InvalidDataException("Probe did not initialize and release both directions.");

foreach (var (failure, status) in new (Exception, CodecProbeStatus)[]
{
    (new InvalidOperationException("native", new DllNotFoundException()), CodecProbeStatus.LibraryMissing),
    (new EntryPointNotFoundException(), CodecProbeStatus.LibraryMissing),
    (new NotSupportedException(), CodecProbeStatus.Unsupported),
    (new IOException(), CodecProbeStatus.InitializationFailed)
})
{
    fake.Failure = failure;
    var result = ProbeEncoder(H264AnnexB, settings);
    if (result.Status != status || result.Available || result.Error != failure)
        throw new InvalidDataException("Lost error classification or original failure.");
    Require(ProbeDecoder(H264AnnexB));
}

fake.Failure = null;
if (ProbeEncoder(H264AnnexB, settings, "unknown") is not
        { Status: CodecProbeStatus.Unsupported, Error: PlatformNotSupportedException } ||
    ProbeEncoder(Av1, settings with { MaxBFrames = 1 }, "vaapi").Status != CodecProbeStatus.Unsupported ||
    ProbeEncoder(AudioStreamCodec.Opus, new AudioEncoderSettings(SampleRate: 0)).Available ||
    ProbeDecoder((AudioStreamCodec)99).Available)
    throw new InvalidDataException("An unsupported choice was accepted.");
foreach (var backend in HardwareEncoders.Select(route => route.Backend).Distinct())
    if (ProbeEncoder(Vp9, settings, backend).Error?.GetType() != typeof(NotSupportedException))
        throw new IOException($"Expected an unsupported encoder codec on the defined {backend} backend.");

if (ProbeEncoder(Av1, settings, "media-foundation").Status != CodecProbeStatus.Unsupported)
    throw new InvalidDataException("Incorrect Media Foundation hardware selection.");
if (ProbeEncoder(H264AnnexB, settings with { H264Profile = 66, MaxBFrames = 1 }).Status != CodecProbeStatus.Unsupported)
    throw new InvalidDataException("Unexpected B-frame support.");

// Explicit factories reject invalid AVC overrides. Media Foundation forwards levels
// to the driver, so use an invalid profile there to avoid depending on hardware.
foreach (var (backend, codec) in HardwareEncoders)
{
    var registry = CreateHardwareRegistry(backend, codec);
    registry.RegisterEncoder(fake);
    try
    {
        var invalid = backend == "media-foundation" ? settings with { H264Profile = 110 } : settings with { H264Level = 999 };
        using var unexpected = registry.CreateEncoder(codec, invalid);
        throw new InvalidDataException($"Software fallback for {backend}/{codec}.");
    }
    catch (NotSupportedException) { }
}
Console.WriteLine("PASS: probe lifetime, independent directions, error classification, hardware choices and strict selection.");

static void CheckRouteOrder(VideoEncoderSettings settings)
{
    // Public declaration order and automatic publishing preference are independent.
    static void Check(string name, IReadOnlyList<(string, VideoStreamCodec)> actual,
        params (string, VideoStreamCodec)[] expected)
    {
        if (!actual.SequenceEqual(expected))
            throw new InvalidDataException($"Unexpected {name} order: {string.Join(", ", actual)}");
    }

    const string mf = "media-foundation", vt = "video-toolbox", va = "vaapi";
    const string enc = "nvenc", dec = "nvdec", vk = "vulkan";
    if (OperatingSystem.IsWindows())
    {
        Check(nameof(HardwareEncoders), HardwareEncoders, (enc, H264AnnexB), (enc, HevcAnnexB), (enc, Av1),
            (mf, H264AnnexB), (mf, HevcAnnexB), (vk, H264AnnexB), (vk, HevcAnnexB));
        Check(nameof(HardwareDecoders), HardwareDecoders, (vk, Av1), (dec, H264AnnexB), (dec, HevcAnnexB), (dec, Av1),
            (mf, Av1), (mf, H264AnnexB), (mf, HevcAnnexB));
        Check(nameof(HlgEncoders), HlgEncoders, (enc, HevcAnnexB), (enc, Av1), (mf, HevcAnnexB), (vk, HevcAnnexB));
        Check(nameof(HlgHardwareDecoders), HlgHardwareDecoders, (mf, Av1), (mf, HevcAnnexB),
            (dec, HevcAnnexB), (dec, Av1), (vk, Av1));
    }
    else if (OperatingSystem.IsLinux())
    {
        Check(nameof(HardwareEncoders), HardwareEncoders, (enc, H264AnnexB), (enc, HevcAnnexB), (enc, Av1),
            (vk, H264AnnexB), (vk, HevcAnnexB), (va, H264AnnexB), (va, HevcAnnexB), (va, Av1));
        Check(nameof(HardwareDecoders), HardwareDecoders, (vk, Av1), (dec, H264AnnexB), (dec, HevcAnnexB), (dec, Av1),
            (va, H264AnnexB), (va, HevcAnnexB), (va, Av1));
        Check(nameof(HlgEncoders), HlgEncoders, (enc, HevcAnnexB), (enc, Av1), (va, HevcAnnexB), (va, Av1), (vk, HevcAnnexB));
        Check(nameof(HlgHardwareDecoders), HlgHardwareDecoders, (va, HevcAnnexB), (va, Av1),
            (dec, HevcAnnexB), (dec, Av1), (vk, Av1));
    }
    else if (OperatingSystem.IsMacOS())
    {
        Check(nameof(HardwareEncoders), HardwareEncoders, (vt, H264AnnexB), (vt, HevcAnnexB));
        Check(nameof(HardwareDecoders), HardwareDecoders, (vt, H264AnnexB), (vt, HevcAnnexB), (vt, Av1));
        Check(nameof(HlgEncoders), HlgEncoders, (vt, HevcAnnexB));
        Check(nameof(HlgHardwareDecoders), HlgHardwareDecoders, (vt, Av1), (vt, HevcAnnexB));
    }

    string[] hevc = OperatingSystem.IsWindows() ? [mf, enc, vk] : OperatingSystem.IsLinux() ? [va, enc, vk] : [vt];
    string[] av1 = OperatingSystem.IsWindows() ? [enc] : OperatingSystem.IsLinux() ? [va, enc] : [];
    foreach (bool hlg in new[] { false, true })
        if (!GetPublishingHardware(HevcAnnexB, settings, hlg).SequenceEqual(hevc) ||
            !GetPublishingHardware(Av1, settings, hlg).SequenceEqual(av1))
            throw new InvalidDataException($"Wrong publishing preference for HLG={hlg}.");

    string[] primary = OperatingSystem.IsWindows() ? [mf, dec] : OperatingSystem.IsLinux() ? [va, dec] : [vt];
    string[] playbackAv1 = OperatingSystem.IsMacOS() ? [vt] : [.. primary, vk];
    foreach (bool hlg in new[] { false, true })
        if (!GetPlaybackHardware(HevcAnnexB, hlg).SequenceEqual(primary) ||
            !GetPlaybackHardware(Av1, hlg).SequenceEqual(playbackAv1) ||
            !GetPlaybackHardware(H264AnnexB, hlg).SequenceEqual(hlg ? [] : primary) ||
            GetPlaybackHardware(Vp9, hlg).Any() || GetPlaybackHardware((VideoStreamCodec)99, hlg).Any())
            throw new InvalidDataException($"Wrong playback preference for HLG={hlg}.");

    var hlgRoutes = HlgEncoders;
    foreach (var codec in new[] { H264AnnexB, HevcAnnexB, Av1, Vp8, Vp9 })
    {
        (string, int)? standard = codec is H264AnnexB or HevcAnnexB && !OperatingSystem.IsLinux()
            ? (OperatingSystem.IsWindows() ? mf : vt, 16) : null;
        if (GetBFrameEncoder(codec) != standard)
            throw new InvalidDataException($"Unexpected default reorder route for {codec}.");
        foreach (var backend in new[] { mf, vt, va, enc, dec, vk, "unknown" })
            if ((!HardwareEncoders.Contains((backend, codec)) &&
                 (GetVideoEncoderOptions(codec, backend) != null || GetBFrameEncoder(codec, backend) != null)) ||
                hlgRoutes.Contains((backend, codec)) != (GetHlgVideoEncoderOptions(codec, backend) != null))
                throw new InvalidDataException($"Encoder controls disagree with declared routes for {backend}/{codec}.");
    }
    Console.WriteLine("PASS: ordered SDR and HLG hardware routes and publishing preference.");
}

static void CheckProviders(VideoEncoderSettings settings)
{
    // Missing drivers/libraries should leave the provider and direction visible.
    var video = ProbeVideoProviders(settings);
    var audio = ProbeAudioProviders(new());
    if (video.Any(row => row.VideoOptions != (row.Encoder == null ? null : GetVideoEncoderOptions(row.Codec, row.Backend))) ||
        audio.Any(row => row.VideoOptions != null ||
            row.AacOptions != (row.Codec == AudioStreamCodec.AacRaw ? GetAacEncoderOptions(48_000) : null)))
        throw new IOException("Incorrect video controls on provider rows.");
    foreach (var codec in VideoCodecRegistry.Shared.GetCodecs())
    {
        var routes = video.Where(row => row.Codec == codec && row.Backend == null).ToArray();
        int encoders = OperatingSystem.IsLinux() && codec == HevcAnnexB ? 0 : 1;
        if (routes.Count(row => row.Encoder != null) != encoders || routes.Count(row => row.Decoder != null) != 1)
            throw new IOException($"Incorrect default directions for {codec}.");
    }
    var gpu = video.Where(row => row.Mode == CodecProviderMode.Hardware).ToArray();
    if (gpu.Length != HardwareEncoders.Union(HardwareDecoders).Count())
        throw new IOException("Incorrect number of hardware routes.");
    foreach (var pair in HardwareEncoders.Union(HardwareDecoders))
    {
        var row = gpu.Single(r => r.Backend == pair.Backend && r.Codec == pair.Codec);
        if (row.Provider != HardwareProviderName(pair.Backend) || (row.Encoder != null) != HardwareEncoders.Contains(pair)
            || (row.Decoder != null) != HardwareDecoders.Contains(pair))
            throw new IOException($"Incorrect hardware provider or direction for {pair}.");
    }
    var vp9 = video.Single(row => row.Codec == Vp9 && row.Backend == null);
    if (vp9.Provider != "libvpx" || vp9.Mode != CodecProviderMode.Software ||
        audio.Single(row => row.Codec == AudioStreamCodec.Opus) is not
            { Provider: "libopus", Mode: CodecProviderMode.Software, Encoder: not null, Decoder: not null })
        throw new IOException("Missing software providers.");
    if (OperatingSystem.IsLinux() &&
        (video.Any(row => row.Provider == "x265") ||
         video.Single(row => row.Backend == null && row.Codec == HevcAnnexB && row.Decoder != null) is not
             { Encoder: null, Provider: "libde265" or "VA-API" or "NVDEC" }))
        throw new IOException("HEVC encoder and decoder should have independent providers.");
    if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
    {
        var high = ProbeAudioProviders(new(SampleRate: 96_000));
        var playback = OperatingSystem.IsWindows() ? "Media Foundation" : "AVAudioConverter";
        if (high.Single(row => row.Provider == "FDK-AAC") is not { Encoder: not null, Decoder: null, AacOptions.IsFallback: true } ||
            high.Single(row => row.Provider == playback) is not { Decoder: not null, Encoder: null, AacOptions: null })
            throw new IOException("96 kHz encoder and 48 kHz playback routes were merged.");
    }

    var custom = new TestFactory { Failure = new IOException("custom encoder") };
    VideoCodecRegistry.Shared.RegisterEncoder(custom);
    VideoCodecRegistry.Shared.Register(custom);
    var registered = ProbeVideoProviders(settings).Where(row => row.Provider == custom.Identifier).ToArray();
    if (registered.Length != custom.Codecs.Count || custom.Closed != registered.Length ||
        registered.Any(row => row.Mode != CodecProviderMode.Auto || row.Backend != null || row.VideoOptions != null ||
            row.Decoder?.Available != true || row.Encoder?.Error != custom.Failure))
        throw new IOException("Custom provider identity, failure or disposal was lost.");
    var opus = new TestOpusFactory();
    AudioCodecRegistry.Shared.RegisterEncoder(opus);
    AudioCodecRegistry.Shared.Register(opus);
    var customAudio = ProbeAudioProviders(new()).Single(row => row.Codec == AudioStreamCodec.Opus);
    if (customAudio.Provider != opus.Identifier || customAudio.Mode != CodecProviderMode.Auto ||
        customAudio.Encoder?.Status != CodecProbeStatus.Unsupported ||
        customAudio.Decoder?.Status != CodecProbeStatus.InitializationFailed || opus.Checks != 2)
        throw new IOException("Wrong custom audio provider, direction, or repeated availability check.");
    var aac = new TestAacFactory();
    AudioCodecRegistry.Shared.RegisterEncoder(aac);
    var aacRow = ProbeAudioProviders(new()).Single(row => row.Codec == AudioStreamCodec.AacRaw && row.Encoder != null);
    _ = GetAacEncoderOptions(48_000)!.ProbeBitrates(48_000, 2, [128_000]);
    if (aacRow.Provider != aac.Identifier || aacRow.AacOptions != null || aac.Checks != 1)
        throw new IOException("AAC probes conflated custom and built-in encoder routes.");
    Console.WriteLine("PASS: provider names, independent directions, hardware modes, custom registrations and failures.");
}

static void Require(CodecProbeResult result)
{
    if (!result.Available || result.Error != null)
        throw new IOException($"Unexpected probe result: {result.Status}", result.Error);
}

sealed class TestAacFactory : IAudioEncoderFactory
{
    public string Identifier => "custom-aac";
    public IReadOnlyCollection<AudioStreamCodec> Codecs => [AudioStreamCodec.AacRaw];
    public int Checks;
    public bool IsAvailable(AudioStreamCodec codec, AudioEncoderSettings settings) { Checks++; return true; }
    public IAudioEncoder Create(AudioStreamCodec codec, AudioEncoderSettings settings) => throw new NotSupportedException();
}

sealed class TestOpusFactory : IAudioEncoderFactory, IAudioDecoderFactory
{
    public string Identifier => "custom-opus";
    public IReadOnlyCollection<AudioStreamCodec> Codecs => [AudioStreamCodec.Opus];
    public int Checks;
    public bool IsAvailable(AudioStreamCodec codec, AudioEncoderSettings settings) { Checks++; return true; }
    public bool IsAvailable(AudioStreamCodec codec) { Checks++; return true; }
    public IAudioEncoder Create(AudioStreamCodec codec, AudioEncoderSettings settings) => throw new NotSupportedException();
    public IAudioDecoder Create(AudioStreamCodec codec) => throw new IOException();
}

sealed class TestFactory : IVideoEncoderFactory, IVideoDecoderFactory
{
    public string Identifier => "fixture";
    public IReadOnlyCollection<VideoStreamCodec> Codecs => [H264AnnexB, HevcAnnexB, Av1];
    public bool IsAvailable(VideoStreamCodec codec, VideoEncoderSettings settings) => true;
    public bool IsAvailable(VideoStreamCodec codec) => true;
    public int Closed;
    public bool IncludePps;
    public int HeaderPhase;
    public VideoEncoderSettings? Settings;
    public Exception? Failure;
    public IVideoEncoder Create(VideoStreamCodec codec, VideoEncoderSettings settings)
    {
        Settings = settings;
        if (Failure != null) throw Failure;
        return new Session(this);
    }
    public IVideoDecoder Create(VideoStreamCodec codec, VideoDecoderOutput output) => new Session(this);

    sealed class Session(TestFactory owner) : IVideoEncoder, IVideoDecoder
    {
        public void Dispose() => owner.Closed++;
        private int phase;
        public byte[]? ReadSequenceHeader()
        {
            if (phase == 2 && owner.HeaderPhase != 2) throw new InvalidOperationException("Already drained.");
            return phase != 0 && phase == owner.HeaderPhase
                ? [0, 0, 1, 0x67, 100, 0, 41, 0x80, 0, 0, 1, 0x68, 0x80] : null;
        }
        public IReadOnlyList<EncodedSample> Encode(ReadOnlySpan<byte> frame, long time, long duration)
        {
            var settings = owner.Settings!;
            int pixels = settings.Width * settings.Height;
            if (time != 0 || duration != TimeSpan.TicksPerSecond / settings.FrameRate ||
                frame.Length != pixels * 3 / 2 || frame[..pixels].ContainsAnyExcept((byte)16) ||
                frame[pixels..].ContainsAnyExcept((byte)128))
                throw new IOException("Invalid WHIP probe frame.");
            phase = 1;
            return owner.HeaderPhase != 0 ? [new([0, 0, 1, 0x65, 1], 0)]
                : [new([0, 0, 1, 0x67, 100, 0, 41, 0x80], 0)];
        }
        public IReadOnlyList<EncodedSample> Drain()
        {
            phase = 2;
            return owner.IncludePps ? [new([0, 0, 0, 1, 0x68, 0x80, 0, 0, 1, 0x65, 1], 0)] : [];
        }
        public int SetTargetBitrate(int bitrate) => throw new NotSupportedException();
        public void RequestKeyFrame() => throw new NotSupportedException();
        public void Push(ReadOnlySpan<byte> data, TimeSpan presentationTime, TimeSpan? decodeTime = null) => throw new NotSupportedException();
        public void Reset() => throw new NotSupportedException();
        void IVideoDecoder.Drain() => throw new NotSupportedException();
    }
}
