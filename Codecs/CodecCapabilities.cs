using HaishinKit.Mixer.Graphics;
using HaishinKit.Mixer.Video;
using HaishinKit.Playback;
using HaishinKit.Streaming;

namespace HaishinKit.Codecs;

public enum CodecProbeStatus { Available, LibraryMissing, Unsupported, InitializationFailed }

/// <summary>Device and library state at the instant of the probe. Error retains the original failure.</summary>
public sealed record CodecProbeResult(CodecProbeStatus Status, Exception? Error = null)
{
    public bool Available => Status == CodecProbeStatus.Available;
}

/// <summary>How the provider selects its implementation. Auto includes application registrations.</summary>
public enum CodecProviderMode { Auto, Software, Hardware }

/// <summary>Independent initialization results for a codec and provider. A null direction was not probed.</summary>
/// <remarks>Backend is the explicit GPU selector, or null for the shared registry. Provider names
/// identify the preferred route at initialization, not telemetry from a running stream.</remarks>
public sealed record CodecProviderProbe<TCodec>(TCodec Codec, string Provider, CodecProviderMode Mode,
    CodecProbeResult? Encoder, CodecProbeResult? Decoder, string? Backend = null) where TCodec : struct, Enum
{
    /// <summary>Built-in video controls, even if initialization failed. Null for custom providers,
    /// decoder-only routes and audio. Check Encoder.Available separately.</summary>
    public VideoEncoderOptions? VideoOptions { get; internal init; }
    /// <summary>Built-in AAC encoder route, including when initialization failed. Null for custom encoders.</summary>
    public AacEncoderOptions? AacOptions { get; internal init; }
}

/// <summary>Checks local codec initialization. Run on a worker thread (MTA on Windows).</summary>
/// <remarks>Probing owns and releases independent sessions. It does not reserve a device or guarantee
/// that future samples, profiles, or concurrent sessions will work.</remarks>
public static partial class CodecCapabilities
{
    internal static CodecProbeResult Probe(Action initialize)
    {
        try
        {
            initialize();
            return new(CodecProbeStatus.Available);
        }
        catch (Exception error) when (error is not (OutOfMemoryException or OperationCanceledException))
        {
            var status = error.GetBaseException() switch
            {
                DllNotFoundException or EntryPointNotFoundException or BadImageFormatException => CodecProbeStatus.LibraryMissing,
                NotSupportedException or ArgumentException => CodecProbeStatus.Unsupported,
                _ => CodecProbeStatus.InitializationFailed
            };
            return new(status, error);
        }
    }

    /// <summary>Checks SDR playback decoder initialization with the shared registry.</summary>
    public static CodecProbeResult ProbeDecoder(VideoStreamCodec codec) =>
        Probe(() => PlaybackDecoderProbe.Initialize(codec));

    /// <summary>Checks 48 kHz stereo playback decoder initialization.</summary>
    public static CodecProbeResult ProbeDecoder(AudioStreamCodec codec) =>
        Probe(() => PlaybackDecoderProbe.Initialize(codec));

    /// <summary>Opens and releases the shared registry's audio encoder for these settings.</summary>
    public static CodecProbeResult ProbeEncoder(AudioStreamCodec codec, AudioEncoderSettings settings) =>
        Probe(() => { using var encoder = AudioCodecRegistry.Shared.CreateEncoder(codec, settings); });

    /// <summary>Returns the desktop factory and upper bound for reordered SDR publishing.
    /// Null means the requested route does not expose B-frame control. Probe the exact
    /// settings before use, since a particular driver can impose a lower limit.</summary>
    public static (string FactoryIdentifier, int MaxBFrames)? GetBFrameEncoder(VideoStreamCodec codec,
        string? hardware = null)
    {
        if (codec is not (VideoStreamCodec.H264AnnexB or VideoStreamCodec.HevcAnnexB)) return null;
#if WINDOWS
        if (OperatingSystem.IsWindows() && hardware is null) return ("media-foundation", 16);
        if (OperatingSystem.IsWindows() && hardware == "media-foundation")
            return (MediaFoundation.MediaFoundationHardwareEncoderFactory.FactoryIdentifier, 16);
        if (OperatingSystem.IsWindows() && hardware == "nvenc")
            return ("media-foundation-nvenc", 4);
#else
        if (OperatingSystem.IsMacOS() && hardware is null or "video-toolbox")
            return (hardware is null ? "video-toolbox" : "video-toolbox-hardware", 16);
        if (OperatingSystem.IsLinux())
            return (hardware, codec) switch
            {
                (null, VideoStreamCodec.HevcAnnexB) when SoftwareVideoCodecs.HasEncoder(codec) => ("linux-software", 16),
                ("nvenc", _) => ("nvenc", 4),
                ("vaapi", _) => ("vaapi", 16),
                _ => null
            };
#endif
        return null;
    }

    /// <summary>Returns built-in SDR encoder controls without opening a device, or null for an
    /// unsupported codec/backend pair. Omit hardware for the standard desktop encoder.
    /// For a registry with custom providers use the VideoOptions on the actual probe row.</summary>
    public static VideoEncoderOptions? GetVideoEncoderOptions(VideoStreamCodec codec, string? hardware = null)
    {
        if (!Enum.IsDefined(codec) || hardware != null && !HardwareEncoders.Contains((hardware, codec)))
            return null;
#if WINDOWS
        if (!OperatingSystem.IsWindows()) return null;
#else
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return null;
#endif
        if (hardware == null && !SoftwareVideoCodecs.HasEncoder(codec)) return null;
        bool avc = codec == VideoStreamCodec.H264AnnexB && hardware is null or "video-toolbox" or "nvenc" or "vaapi" or "media-foundation";
        return new(avc, avc, GetBFrameEncoder(codec, hardware)?.MaxBFrames ?? 0,
            codec is VideoStreamCodec.Vp8 or VideoStreamCodec.Vp9 ? 2 : null, SupportsLiveBitrate: true)
        {
            RequiresReorderGop = hardware is "nvenc" or "vaapi",
            UsesNvencLevels = hardware == "nvenc" && avc,
            FixedH264Profile = hardware == "vulkan" && codec == VideoStreamCodec.H264AnnexB ? 100 : null,
            SupportsKeyFrameRequest = true
        };
    }

    /// <summary>Controls for the built-in P010 HLG route, independent of driver availability.
    /// Use HlgEncoders for the explicit hardware and software choices on this target.
    /// All current HLG routes require MaxBFrames = 0, including those with SDR reorder support.</summary>
    public static VideoEncoderOptions? GetHlgVideoEncoderOptions(VideoStreamCodec codec, string? hardware = null)
    {
        if (HlgVideoOutput.FindFactory(codec, hardware) == null) return null;
        return new(false, false, 0, null, SupportsLiveBitrate: true) { SupportsKeyFrameRequest = true };
    }

    /// <summary>Explicit HLG routes. The default Linux HEVC route already uses x265.</summary>
    public static IReadOnlyList<(string Backend, VideoStreamCodec Codec)> HlgEncoders =>
        new[] { "nvenc", "media-foundation", "vaapi", "x265", "video-toolbox", "vulkan" }
            .SelectMany(backend => new[] { VideoStreamCodec.HevcAnnexB, VideoStreamCodec.Av1 }
                .Where(codec => HlgVideoOutput.FindFactory(codec, backend) != null)
                .Select(codec => (backend, codec))).ToList().AsReadOnly();

    /// <summary>Checks the built-in Main10 HLG encoders on a worker thread. Each route
    /// encodes a black P010 keyframe. This does not probe HLG playback or live controls.</summary>
    public static IReadOnlyList<CodecProviderProbe<VideoStreamCodec>> ProbeHlgVideoProviders(VideoEncoderSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var rows = new List<CodecProviderProbe<VideoStreamCodec>>();
        foreach (var codec in new[] { VideoStreamCodec.Av1, VideoStreamCodec.HevcAnnexB })
        {
            if (GetHlgVideoEncoderOptions(codec) is not { } options) continue;
            var provider = codec == VideoStreamCodec.HevcAnnexB && OperatingSystem.IsWindows()
                ? new Provider("Windows HEVC / NVENC", CodecProviderMode.Hardware)
                : VideoProvider(codec, null, decoding: false);
            rows.Add(new(codec, provider.Name, provider.Mode, HlgVideoOutput.ProbeEncoder(codec, settings), null)
            {
                VideoOptions = options
            });
        }
        foreach (var (backend, codec) in HlgEncoders)
        {
            var options = GetHlgVideoEncoderOptions(codec, backend);
            rows.Add(new(codec, HardwareProviderName(backend), backend == "x265" ? CodecProviderMode.Software : CodecProviderMode.Hardware,
                HlgVideoOutput.ProbeEncoder(codec, settings, backend), null, backend) { VideoOptions = options });
        }
        return rows.AsReadOnly();
    }

    /// <summary>Optionally include default RTMP playback and explicitly selectable HLG decoders.
    /// The single-argument overload retains its encoder-only behavior.</summary>
    public static IReadOnlyList<CodecProviderProbe<VideoStreamCodec>> ProbeHlgVideoProviders(
        VideoEncoderSettings settings, bool includeDecoders)
    {
        var encoders = ProbeHlgVideoProviders(settings);
        if (!includeDecoders || encoders.Count == 0) return encoders;
        var rows = encoders.ToList();
        void AddDecoder(CodecProviderProbe<VideoStreamCodec> decoder)
        {
            int index = rows.FindIndex(row => row.Backend == decoder.Backend && row.Codec == decoder.Codec &&
                row.Provider == decoder.Provider && row.Mode == decoder.Mode);
            if (index < 0) rows.Add(decoder);
            else rows[index] = rows[index] with { Decoder = decoder.Decoder };
        }

        // Reuse the individual hardware checks in automatic selection order.
        // A successful probe records a preference, not a guarantee for a particular bitstream.
        var decoders = ProbeHlgDecoderProviders();
        foreach (var codec in new[] { VideoStreamCodec.Av1, VideoStreamCodec.HevcAnnexB })
        {
            var preferred = decoders.FirstOrDefault(row => row.Codec == codec && row.Decoder?.Available == true);
            if (preferred != null)
            {
                AddDecoder(new(codec, preferred.Provider, CodecProviderMode.Auto, null, preferred.Decoder));
                continue;
            }
            var provider = VideoProvider(codec, null, decoding: true);
            var result = Probe(() =>
            {
                if (!VideoCodecRegistry.HasHostHlg(codec))
                    throw new NotSupportedException($"Default {codec} HLG playback is unavailable.");
            });
            if (!result.Available && decoders.FirstOrDefault(row => row.Codec == codec) is { } first)
            {
                provider = new(first.Provider, CodecProviderMode.Auto);
                if (first.Decoder?.Status == CodecProbeStatus.LibraryMissing) result = first.Decoder;
            }
            AddDecoder(new(codec, provider.Name, provider.Mode, null, result));
        }
        foreach (var decoder in decoders) AddDecoder(decoder);
        return rows.AsReadOnly();
    }

    private static string? ProbeFactory(VideoStreamCodec codec, VideoEncoderSettings settings, string? hardware)
    {
        // Automatic selection may choose an application-defined factory with its own controls.
        if (hardware != null && GetVideoEncoderOptions(codec, hardware)?.SupportsOverrides(settings) != true)
            throw new NotSupportedException("This hardware encoder does not support the requested overrides.");
        return settings.MaxBFrames == 0 ? null : GetBFrameEncoder(codec, hardware)?.FactoryIdentifier
            ?? throw new NotSupportedException("This encoder does not support B-frame control.");
    }

    /// <summary>Opens the SDR encoder with the supplied settings. Explicit hardware, AVC level
    /// or B-frame requests also submit a black NV12 picture and check for compressed output.</summary>
    /// <remarks>Omit hardware to use the shared registry, including VideoToolbox on macOS.</remarks>
    public static CodecProbeResult ProbeEncoder(VideoStreamCodec codec, VideoEncoderSettings settings,
        string? hardware = null) => Probe(() =>
    {
        var registry = hardware == null ? VideoCodecRegistry.Shared : CreateHardwareRegistry(hardware, codec);
        using var encoder = registry.CreateEncoder(codec, settings, ProbeFactory(codec, settings, hardware));
        if (hardware == null && settings.MaxBFrames == 0 && settings.H264Level == null) return;
        CheckFirstPicture(encoder, settings);
    });

    private static void CheckFirstPicture(IVideoEncoder encoder, VideoEncoderSettings settings)
    {

        var pixels = new byte[Nv12Size.ByteCount(settings.Width, settings.Height)];
        int luma = settings.Width * settings.Height;
        pixels.AsSpan(0, luma).Fill(16);
        pixels.AsSpan(luma).Fill(128);
        var packets = encoder.Encode(pixels, 0, TimeSpan.TicksPerSecond / settings.FrameRate);
        // Windows NVENC can delay the first picture until drain and omit keyframe metadata.
        if (!packets.Concat(encoder.Drain()).Any(packet => packet.Data.Length > 0 && packet.IsKeyFrame != false))
            throw new IOException("The requested encoder did not return an initial picture.");
    }

    /// <summary>Display name for an explicit encoder or decoder backend.</summary>
    public static string HardwareProviderName(string backend)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backend);
        return backend switch
        {
            "video-toolbox" => "VideoToolbox",
            "media-foundation" => "Media Foundation",
            "vulkan" => "Vulkan Video",
            "vaapi" => "VA-API",
            "x265" => "x265",
            _ => backend.ToUpperInvariant()
        };
    }

    /// <summary>Probes each default SDR route and each explicit GPU route, grouped by provider.</summary>
    /// <remarks>Registered factories are reported by their identifier. An automatic video decoder
    /// can change providers during startup until the first picture is delivered.</remarks>
    public static IReadOnlyList<CodecProviderProbe<VideoStreamCodec>> ProbeVideoProviders(VideoEncoderSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var rows = new List<CodecProviderProbe<VideoStreamCodec>>();
        var registry = VideoCodecRegistry.Shared;
        foreach (var codec in registry.GetCodecs())
        {
            string? encoder = null, decoder = null;
            var decode = Probe(() => PlaybackDecoderProbe.Initialize(codec, out decoder));
            var encode = Probe(() =>
            {
                using var instance = registry.CreateEncoder(codec, settings, ProbeFactory(codec, settings, null), out encoder);
                if (settings.MaxBFrames != 0 || settings.H264Level != null) CheckFirstPicture(instance, settings);
            });
            AddRoutes(rows, codec, VideoProvider(codec, encoder, false), VideoProvider(codec, decoder, true), encode, decode,
                encoder == null ? GetVideoEncoderOptions(codec) : null);
        }
        foreach (var route in HardwareEncoders.Union(HardwareDecoders))
        {
            var (backend, codec) = route;
            var encode = HardwareEncoders.Contains(route) ? ProbeEncoder(codec, settings, backend) : null;
            var decode = HardwareDecoders.Contains(route) ? ProbeDecoder(codec, backend) : null;
            rows.Add(new(codec, HardwareProviderName(backend), CodecProviderMode.Hardware, encode, decode, backend)
            {
                VideoOptions = GetVideoEncoderOptions(codec, backend)
            });
        }
        return rows.GroupBy(row => row.Provider).SelectMany(group => group).ToList().AsReadOnly();
    }

    /// <summary>Probes each audio encoder at the requested settings and each playback decoder at 48 kHz stereo.</summary>
    public static IReadOnlyList<CodecProviderProbe<AudioStreamCodec>> ProbeAudioProviders(AudioEncoderSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var rows = new List<CodecProviderProbe<AudioStreamCodec>>();
        var registry = AudioCodecRegistry.Shared;
        foreach (var codec in registry.GetCodecs())
        {
            string? encoder = null, decoder = null;
            var encode = Probe(() => { using var instance = registry.CreateEncoder(codec, settings, null, out encoder); });
            var decode = Probe(() => PlaybackDecoderProbe.Initialize(codec, out decoder));
            AddRoutes(rows, codec, AudioProvider(codec, encoder, settings.SampleRate), AudioProvider(codec, decoder, 48_000),
                encode, decode, aacOptions: codec == AudioStreamCodec.AacRaw && encoder == null
                    ? GetAacEncoderOptions(settings.SampleRate) : null);
        }
        return rows.AsReadOnly();
    }

    readonly record struct Provider(string Name, CodecProviderMode Mode);

    static void AddRoutes<T>(List<CodecProviderProbe<T>> rows, T codec, Provider encoder, Provider decoder,
        CodecProbeResult encode, CodecProbeResult decode, VideoEncoderOptions? options = null,
        AacEncoderOptions? aacOptions = null) where T : struct, Enum
    {
        rows.Add(new(codec, encoder.Name, encoder.Mode, encode, encoder == decoder ? decode : null) { VideoOptions = options, AacOptions = aacOptions });
        if (encoder != decoder) rows.Add(new(codec, decoder.Name, decoder.Mode, null, decode));
    }

    static Provider VideoProvider(VideoStreamCodec codec, string? registration, bool decoding)
    {
        if (registration != null) return new(registration, CodecProviderMode.Auto);
        return codec switch
        {
            VideoStreamCodec.Vp8 or VideoStreamCodec.Vp9 => new("libvpx", CodecProviderMode.Software),
            VideoStreamCodec.Av1 => new("libaom", CodecProviderMode.Software),
            VideoStreamCodec.H264AnnexB or VideoStreamCodec.HevcAnnexB when OperatingSystem.IsMacOS()
                => new("VideoToolbox", CodecProviderMode.Auto),
            VideoStreamCodec.H264AnnexB or VideoStreamCodec.HevcAnnexB when OperatingSystem.IsWindows()
                => new("Media Foundation", CodecProviderMode.Software),
            VideoStreamCodec.H264AnnexB => new("OpenH264", CodecProviderMode.Software),
            VideoStreamCodec.HevcAnnexB => new(decoding ? "libde265" : "x265", CodecProviderMode.Software),
            _ => new("Standard", CodecProviderMode.Auto)
        };
    }

    static Provider AudioProvider(AudioStreamCodec codec, string? registration, int rate)
    {
        if (registration != null) return new(registration, CodecProviderMode.Auto);
        return codec switch
        {
            AudioStreamCodec.Opus => new("libopus", CodecProviderMode.Software),
            AudioStreamCodec.AacRaw when GetAacEncoderOptions(rate) is { } route => new(route.Provider, route.Mode),
            _ => new("Standard", CodecProviderMode.Auto)
        };
    }

    static readonly (string Backend, IVideoEncoderFactory Factory)[] Hardware = GetHardware();

    // A portable net10.0 caller on Windows can register Vulkan directly even when
    // the platform-specific provider list is empty. Never match user factories by name.
    internal static bool IsHardwareEncoder(IVideoEncoderFactory factory) =>
#if WINDOWS
        factory is MediaFoundation.MediaFoundationDxgiEncoderFactory ||
#endif
        factory is RequiredHardware or VulkanVideo.VulkanVideoEncoderFactory ||
        Hardware.Any(entry => entry.Factory.GetType() == factory.GetType());

    /// <summary>Checks an explicit H.264 GPU route including the SPS and PPS needed for a WHIP offer.
    /// Run on a worker thread. No peer or network connection is created.</summary>
    public static CodecProbeResult ProbeWhipH264Encoder(VideoEncoderSettings settings, string hardware) =>
        Probe(() => H264Configuration.Read(settings,
            CreateHardwareRegistry(hardware, VideoStreamCodec.H264AnnexB)));

    static (string Backend, IVideoEncoderFactory Factory)[] GetHardware()
    {
#if WINDOWS
        if (OperatingSystem.IsWindows())
            return [("nvenc", new MediaFoundation.MediaFoundationNvencEncoderFactory { IncludeAv1 = true }),
                    ("media-foundation", new MediaFoundation.MediaFoundationHardwareEncoderFactory()),
                    ("vulkan", new VulkanVideo.VulkanVideoEncoderFactory(inputBt601: true))];
#else
        if (OperatingSystem.IsLinux())
            return [("nvenc", new Linux.LinuxHardwareVideoEncoderFactory("nvenc")),
                    ("vulkan", new VulkanVideo.VulkanVideoEncoderFactory(inputBt601: true)),
                    ("vaapi", new Linux.LinuxHardwareVideoEncoderFactory("vaapi"))];
        if (OperatingSystem.IsMacOS())
            return [("video-toolbox", new VideoToolbox.VideoToolboxEncoderFactory(requireHardware: true))];
#endif
        return [];
    }

    /// <summary>Explicit SDR hardware choices on this target. Probe each pair to test the actual device.
    /// Explicit video-toolbox requires hardware. The macOS default keeps automatic selection.</summary>
    public static IReadOnlyList<(string Backend, VideoStreamCodec Codec)> HardwareEncoders { get; } =
        Hardware.SelectMany(entry => entry.Factory.Codecs.Select(codec => (entry.Backend, codec)))
            .ToList().AsReadOnly();

    /// <summary>Creates a dedicated registry for publishing the requested codec from BT.601 NV12.
    /// Failure to open the requested device propagates to the caller, without software fallback.</summary>
    public static VideoCodecRegistry CreateHardwareRegistry(string hardware, VideoStreamCodec codec)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hardware);
        var factory = Hardware.FirstOrDefault(entry => entry.Backend == hardware).Factory
            ?? throw new PlatformNotSupportedException($"Hardware encoder '{hardware}' is not defined on this target.");
        return CreateHardwareRegistry(hardware, codec, factory);
    }

#if WINDOWS
    /// <summary>Use a shared D3D11 device for Media Foundation or NVENC. Keep the device alive
    /// through drain and disposal. Media Foundation requires a D3D11-aware hardware transform.</summary>
    public static VideoCodecRegistry CreateHardwareRegistry(string hardware, VideoStreamCodec codec, DxgiVideoDevice device)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hardware);
        ArgumentNullException.ThrowIfNull(device);
        IVideoEncoderFactory factory = hardware switch
        {
            "media-foundation" => new MediaFoundation.MediaFoundationHardwareEncoderFactory(device),
            "nvenc" => new MediaFoundation.MediaFoundationNvencEncoderFactory(device, includeH264AndHevc: true),
            _ => throw new NotSupportedException($"Hardware encoder '{hardware}' does not support DXGI input.")
        };
        return CreateHardwareRegistry(hardware, codec, factory);
    }
#endif

    static VideoCodecRegistry CreateHardwareRegistry(string hardware, VideoStreamCodec codec, IVideoEncoderFactory factory)
    {
        if (!factory.Codecs.Contains(codec))
            throw new NotSupportedException($"Hardware encoder '{hardware}' does not support {codec}.");
        var registry = new VideoCodecRegistry();
        registry.RegisterEncoder(new RequiredHardware(factory, codec));
        return registry;
    }

    static (string Backend, IVideoDecoderFactory Factory)[] GetDecoderHardware()
    {
#if WINDOWS
        if (OperatingSystem.IsWindows())
            return [("vulkan", new VulkanVideo.VulkanAv1DecoderFactory()), ("nvdec", new NvdecVideoDecoderFactory()),
                    ("media-foundation", new GpuPlaybackDecoderFactory(VideoStreamCodec.Av1) { RequireHardware = true }),
                    ("media-foundation", new GpuPlaybackDecoderFactory(VideoStreamCodec.H264AnnexB) { RequireHardware = true }),
                    ("media-foundation", new GpuPlaybackDecoderFactory(VideoStreamCodec.HevcAnnexB) { RequireHardware = true })];
#else
        if (OperatingSystem.IsWindows()) return [("vulkan", new VulkanVideo.VulkanAv1DecoderFactory())];
        if (OperatingSystem.IsLinux())
            return [("vulkan", new VulkanVideo.VulkanAv1DecoderFactory()), ("nvdec", new NvdecVideoDecoderFactory()),
                    ("vaapi", new Linux.VaapiVideoDecoderFactory())];
        if (OperatingSystem.IsMacOS())
            return [("video-toolbox", new VideoToolbox.VideoToolboxDecoderFactory(requireHardware: true))];
#endif
        return [];
    }

    static readonly (string Backend, IVideoDecoderFactory Factory)[] DecoderHardware = GetDecoderHardware();

    private static (string Backend, IVideoDecoderFactory Factory)[] GetHlgHardware()
    {
#if WINDOWS
        if (OperatingSystem.IsWindows())
            return [("media-foundation", new MediaFoundation.MediaFoundationHlgDecoderFactory(VideoStreamCodec.Av1)),
                ("media-foundation", new MediaFoundation.MediaFoundationHlgDecoderFactory(VideoStreamCodec.HevcAnnexB)),
                ("nvdec", new NvdecVideoDecoderFactory(hlg: true)),
                ("vulkan", new VulkanVideo.VulkanAv1DecoderFactory(hlg: true))];
#else
        if (OperatingSystem.IsLinux())
            return [("vaapi", new Linux.VaapiVideoDecoderFactory(hlg: true)),
                ("nvdec", new NvdecVideoDecoderFactory(hlg: true)),
                ("vulkan", new VulkanVideo.VulkanAv1DecoderFactory(hlg: true))];
        if (OperatingSystem.IsMacOS())
            return [("video-toolbox", new MacAv1HlgFactory()),
                ("video-toolbox", new VideoToolboxHevcHlgDecoder(requireHardware: true))];
#endif
        return [];
    }

#if !WINDOWS
    sealed class MacAv1HlgFactory : IVideoDecoderFactory
    {
        public string Identifier => "video-toolbox-av1-hlg";
        public IReadOnlyCollection<VideoStreamCodec> Codecs => [VideoStreamCodec.Av1];
        public bool IsAvailable(VideoStreamCodec codec) => codec == VideoStreamCodec.Av1 &&
            VideoToolbox.VideoToolboxAv1Decoder.IsHardwareSupported;
        public IVideoDecoder Create(VideoStreamCodec codec, VideoDecoderOutput output) => IsAvailable(codec)
            ? new VideoToolbox.VideoToolboxAv1Decoder(output, hlg: true, requireHardware: true)
            : throw new NotSupportedException("AV1 HLG hardware decoding is unavailable.");
    }
#endif

    static readonly (string Backend, IVideoDecoderFactory Factory)[] HlgHardware = GetHlgHardware();

    /// <summary>Selectable P010 decoders for HLG playback. Probe separately for driver support.</summary>
    public static IReadOnlyList<(string Backend, VideoStreamCodec Codec)> HlgHardwareDecoders { get; } =
        HlgHardware.SelectMany(entry => entry.Factory.Codecs.Select(codec => (entry.Backend, codec)))
            .ToList().AsReadOnly();

    private static readonly Dictionary<(string, VideoStreamCodec), HlgSelection> HlgSelections =
        HlgHardware.SelectMany(entry => entry.Factory.Codecs.Select(codec =>
            (Key: (entry.Backend, codec), Selection: new HlgSelection(entry.Factory, codec))))
            .ToDictionary(pair => pair.Key, pair => pair.Selection);

    internal static HlgSelection AutomaticHlgSelection(string backend, VideoStreamCodec codec, VideoCodecRegistry registry)
    {
        int budget = registry.HlgMaximumRetainedBytes;
#if WINDOWS
        if (registry.HlgPlaybackDevice is { } device)
        {
            if (backend == "media-foundation") return DxgiHlgSelection(device, codec).WithGpuFrames(budget);
            if (backend == "nvdec")
                return new HlgSelection(new NvdecVideoDecoderFactory(hlg: true)
                    { Device = device, MaximumRetainedBytes = budget }, codec, HlgSelections[(backend, codec)], budget);
        }
#endif
        return HlgSelections[(backend, codec)].WithGpuFrames(budget);
    }

    /// <summary>Requires a P010 decoder for one HLG codec. Other codecs retain their defaults.
    /// Enable HlgPlayback on the RTMP input.</summary>
    public static VideoCodecRegistry CreateHlgDecoderRegistry(string hardware, VideoStreamCodec codec) =>
        CreateHlgDecoderRegistry(hardware, codec, preferGpuFrames: false);

    /// <summary>Optionally keep native pictures for Vulkan AV1, Linux NVDEC, VA-API or VideoToolbox HEVC and AV1
    /// and for Media Foundation HEVC and AV1. Selection and startup probes still require the requested backend.</summary>
    public static VideoCodecRegistry CreateHlgDecoderRegistry(string hardware, VideoStreamCodec codec, bool preferGpuFrames) =>
        CreateHlgDecoderRegistry(hardware, codec, preferGpuFrames, GpuPlaybackDecoderFactory.DefaultHlgMaximumRetainedBytes);

    /// <summary>Set a per-decoder packed byte budget for native HLG pictures.
    /// Defaults to 264 MiB. The newest picture is always kept, even when larger.</summary>
    public static VideoCodecRegistry CreateHlgDecoderRegistry(string hardware, VideoStreamCodec codec,
        bool preferGpuFrames, int maximumRetainedBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hardware);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumRetainedBytes);
        if (!HlgSelections.TryGetValue((hardware, codec), out var selection))
            throw new NotSupportedException($"No {hardware} HLG decoder for {codec} on this platform.");
        return new VideoCodecRegistry { HlgDecoder = preferGpuFrames ? selection.WithGpuFrames(maximumRetainedBytes) : selection };
    }

    internal sealed class HlgSelection(IVideoDecoderFactory factory, VideoStreamCodec selected,
        HlgSelection? probeOwner = null, int? maximumRetainedBytes = null) : IVideoDecoderFactory
    {
        private readonly object gate = new();
        private Task<bool>? pending;
        private readonly int budget = maximumRetainedBytes ?? GpuPlaybackDecoderFactory.DefaultHlgMaximumRetainedBytes;

        // Only an unfinished driver call is shared. A fresh connection rechecks the device.
        internal Task<bool> ProbeForSession()
        {
            if (probeOwner != null) return probeOwner.ProbeForSession();
            lock (gate)
            {
                if (pending is not { IsCompleted: false })
                    pending = Task.Run(() => IsAvailable(selected));
                return pending;
            }
        }

        internal string Provider => HardwareProviderName(factory switch
        {
            VulkanVideo.VulkanAv1DecoderFactory => "vulkan",
            NvdecVideoDecoderFactory => "nvdec",
#if WINDOWS
            _ => "media-foundation"
#else
            Linux.VaapiVideoDecoderFactory => "vaapi",
            _ => "video-toolbox"
#endif
        });

        public string Identifier => factory.Identifier;
        public IReadOnlyCollection<VideoStreamCodec> Codecs => [selected];
        // The shared Vulkan factory caches its first result. HLG sessions must retry after a driver failure.
        public bool IsAvailable(VideoStreamCodec codec) => codec == selected &&
            (factory is VulkanVideo.VulkanAv1DecoderFactory ? VulkanVideo.VulkanAv1Decoder.IsSupported()
                : factory.IsAvailable(codec));
#if WINDOWS
        internal bool UsesMediaFoundation => factory is MediaFoundation.MediaFoundationHlgDecoderFactory;
#endif
        internal HlgSelection WithGpuFrames(int maximumRetainedBytes)
        {
            if (factory is VulkanVideo.VulkanAv1DecoderFactory)
                return new HlgSelection(new VulkanVideo.VulkanAv1DecoderFactory(hlg: true)
                    { MaximumRetainedBytes = maximumRetainedBytes }, selected, this, maximumRetainedBytes);
#if WINDOWS
            if (factory is MediaFoundation.MediaFoundationHlgDecoderFactory)
#else
            if (factory is NvdecVideoDecoderFactory)
                return new HlgSelection(new NvdecVideoDecoderFactory(hlg: true)
                    { MaximumRetainedBytes = maximumRetainedBytes }, selected, this, maximumRetainedBytes);
            if (factory is Linux.VaapiVideoDecoderFactory or VideoToolboxHevcHlgDecoder or MacAv1HlgFactory)
#endif
                return new HlgSelection(factory, selected, this, maximumRetainedBytes);
            return this;
        }

        public IVideoDecoder Create(VideoStreamCodec codec, VideoDecoderOutput output)
        {
            if (codec != selected) throw new NotSupportedException($"Expected {selected}.");
#if WINDOWS
            if (probeOwner != null && factory is MediaFoundation.MediaFoundationHlgDecoderFactory mf)
                return mf.CreatePlayback(output, budget);
#else
            if (probeOwner != null)
            {
                if (factory is Linux.VaapiVideoDecoderFactory va)
                    return GpuPlaybackDecoderFactory.CreatePlayback(output,
                        (gpu, host) => va.CreatePlayback(codec, gpu, host), budget);
                if (factory is VideoToolboxHevcHlgDecoder or MacAv1HlgFactory && AppleVideoFrame.IsSupported)
                    return GpuPlaybackDecoderFactory.CreatePlayback(output,
                        (gpu, host) => (VideoToolbox.VideoToolboxDecoderFactory.CreateGpu(codec, gpu, hlg: true, fallback: host),
                            GpuPlaybackDecoderFactory.MaximumPictures), budget);
            }
#endif
            return factory.Create(codec, output);
        }
    }

    /// <summary>Checks hardware initialization. Bitstream, color and size are checked on the first picture.</summary>
    public static CodecProbeResult ProbeHlgDecoder(VideoStreamCodec codec, string hardware) => Probe(() =>
    {
        var factory = CreateHlgDecoderRegistry(hardware, codec).HlgDecoder!;
#if !WINDOWS
        // VideoToolbox creates the HEVC session only after receiving the parameter sets.
        if (hardware == "video-toolbox" && codec == VideoStreamCodec.HevcAnnexB)
        {
            VideoToolboxHevcHlgDecoder.Verify(requireHardware: true);
            return;
        }
#endif
        using var decoder = factory.Create(codec, static (_, _, _) => { });
    });

    /// <summary>Checks explicit hardware HLG playback routes on a worker thread.</summary>
    public static IReadOnlyList<CodecProviderProbe<VideoStreamCodec>> ProbeHlgDecoderProviders() =>
        HlgHardwareDecoders.Select(pair => new CodecProviderProbe<VideoStreamCodec>(pair.Codec,
            HardwareProviderName(pair.Backend), CodecProviderMode.Hardware, null,
            ProbeHlgDecoder(pair.Codec, pair.Backend), pair.Backend)).ToList().AsReadOnly();

    /// <summary>Explicit SDR decoder choices. Probe separately to check the driver and native bridge.</summary>
    public static IReadOnlyList<(string Backend, VideoStreamCodec Codec)> HardwareDecoders { get; } =
        DecoderHardware.SelectMany(entry => entry.Factory.Codecs.Select(codec => (entry.Backend, codec)))
            .ToList().AsReadOnly();

    /// <summary>Checks hardware initialization. Stream-specific configuration is deferred until the first picture.</summary>
    public static CodecProbeResult ProbeDecoder(VideoStreamCodec codec, string hardware) => Probe(() =>
    {
        var registry = CreateHardwareDecoderRegistry(hardware, codec);
        using var decoder = registry.CreateDecoder(codec, static (_, _, _) => { });
    });

    /// <summary>Creates a per-input registry that requires the specified hardware decoder for one SDR codec.
    /// Other codecs retain their defaults. Use RtmpInput.HlgPlayback for HDR reception.</summary>
    public static VideoCodecRegistry CreateHardwareDecoderRegistry(string hardware, VideoStreamCodec codec) =>
        CreateHardwareDecoderRegistry(hardware, codec, null);

#if WINDOWS
    // A cancelled RTMP connection stops waiting but cannot interrupt the MFT.
    // Share only outstanding probes across retries without rooting the device.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<DxgiVideoDevice, HlgSelection>
        DxgiAv1HlgSelections = new(), DxgiHevcHlgSelections = new();

    /// <summary>Request Media Foundation HEVC or AV1 Main10 HLG playback on a shared D3D11 device.
    /// The caller keeps the device alive until all decoders have stopped.</summary>
    public static VideoCodecRegistry CreateDxgiHlgPlaybackRegistry(DxgiVideoDevice device, VideoStreamCodec codec,
        int maximumRetainedBytes)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumRetainedBytes);
        return new VideoCodecRegistry { HlgDecoder = DxgiHlgSelection(device, codec).WithGpuFrames(maximumRetainedBytes) };
    }

    private static HlgSelection DxgiHlgSelection(DxgiVideoDevice device, VideoStreamCodec codec)
    {
        var selections = codec switch
        {
            VideoStreamCodec.Av1 => DxgiAv1HlgSelections,
            VideoStreamCodec.HevcAnnexB => DxgiHevcHlgSelections,
            _ => throw new NotSupportedException("Expected HEVC or AV1 Main10.")
        };
        return selections.GetValue(device, shared =>
            new HlgSelection(new MediaFoundation.MediaFoundationHlgDecoderFactory(codec, shared), codec));
    }

    /// <summary>Request NVDEC playback on the mixer's D3D11 device. A failed CUDA interop
    /// uses the same decoded picture in host memory. Keep the device alive until playback ends.</summary>
    public static VideoCodecRegistry CreateNvdecPlaybackRegistry(DxgiVideoDevice device, VideoStreamCodec codec,
        bool hlg, int maximumRetainedBytes)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumRetainedBytes);
        var factory = new NvdecVideoDecoderFactory(hlg) { Device = device, MaximumRetainedBytes = maximumRetainedBytes };
        if (!factory.Codecs.Contains(codec)) throw new NotSupportedException($"Unsupported NVDEC playback codec: {codec}.");
        if (hlg)
            return new VideoCodecRegistry
            {
                HlgDecoder = new HlgSelection(factory, codec, HlgSelections[("nvdec", codec)], maximumRetainedBytes)
            };
        var registry = new VideoCodecRegistry();
        registry.Register(new RequiredDecoder(factory, codec));
        return registry;
    }

    /// <summary>Request Media Foundation playback on a shared D3D11 device.
    /// The caller keeps the device alive until all decoders have stopped.</summary>
    public static VideoCodecRegistry CreateDxgiPlaybackRegistry(DxgiVideoDevice device, VideoStreamCodec codec)
    {
        var registry = new VideoCodecRegistry();
        registry.Register(new RequiredDecoder(new GpuPlaybackDecoderFactory(codec, device) { RequireHardware = true }, codec));
        return registry;
    }
#endif

    /// <summary>Prefer native SDR playback frames on supported Vulkan AV1, DXGI, VA-API and VideoToolbox routes.
    /// A host readback still requires the selected hardware decoder.</summary>
    public static VideoCodecRegistry CreateHardwareDecoderRegistry(string hardware, VideoStreamCodec codec, int maximumRetainedBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumRetainedBytes);
        return CreateHardwareDecoderRegistry(hardware, codec, (int?)maximumRetainedBytes);
    }

    private static VideoCodecRegistry CreateHardwareDecoderRegistry(string hardware, VideoStreamCodec codec, int? maximumRetainedBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hardware);
        var factory = DecoderHardware.FirstOrDefault(entry =>
            entry.Backend == hardware && entry.Factory.Codecs.Contains(codec)).Factory;
        if (factory == null)
        {
            if (!DecoderHardware.Any(entry => entry.Backend == hardware))
                throw new PlatformNotSupportedException($"Hardware decoder '{hardware}' is not defined on this target.");
            throw new NotSupportedException($"Hardware decoder '{hardware}' does not support {codec}.");
        }
        if (maximumRetainedBytes is int vulkanBudget && factory is VulkanVideo.VulkanAv1DecoderFactory)
            factory = new VulkanVideo.VulkanAv1DecoderFactory { MaximumRetainedBytes = vulkanBudget };
#if WINDOWS
        if (maximumRetainedBytes is int budget && factory is GpuPlaybackDecoderFactory)
            factory = new GpuPlaybackDecoderFactory(codec) { MaximumRetainedBytes = budget, RequireHardware = true };
#else
        if (maximumRetainedBytes is int nvdecBudget && factory is NvdecVideoDecoderFactory)
            factory = new NvdecVideoDecoderFactory { MaximumRetainedBytes = nvdecBudget };
        if (maximumRetainedBytes is int budget && (factory is Linux.VaapiVideoDecoderFactory ||
            factory is VideoToolbox.VideoToolboxDecoderFactory && AppleVideoFrame.IsSupported))
            factory = new GpuPlaybackDecoderFactory(codec) { MaximumRetainedBytes = budget, RequireHardware = true };
#endif
        var registry = new VideoCodecRegistry();
        registry.Register(new RequiredDecoder(factory, codec));
        return registry;
    }

    sealed class RequiredDecoder(IVideoDecoderFactory factory, VideoStreamCodec selected) : IVideoDecoderFactory
    {
        public string Identifier => factory.Identifier;
        public IReadOnlyCollection<VideoStreamCodec> Codecs => [selected];
        public bool IsAvailable(VideoStreamCodec codec) => codec == selected;
        public IVideoDecoder Create(VideoStreamCodec codec, VideoDecoderOutput output) => factory.Create(codec, output);
    }

    // Do not re-probe the device in IsAvailable. Returning false there would let the registry
    // silently select a built-in encoder if the driver failed or was busy at publication time.
    sealed class RequiredHardware(IVideoEncoderFactory factory, VideoStreamCodec selected) : IVideoEncoderFactory
    {
        public string Identifier => factory.Identifier;
        public IReadOnlyCollection<VideoStreamCodec> Codecs => [selected];
        public bool IsAvailable(VideoStreamCodec codec, VideoEncoderSettings settings) => codec == selected;
        public IVideoEncoder Create(VideoStreamCodec codec, VideoEncoderSettings settings) => factory.Create(codec, settings);
    }
}
