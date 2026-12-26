using HaishinKit.Mixer.Graphics;
using HaishinKit.Streaming;
using static HaishinKit.Streaming.VideoStreamCodec;
using HlgSelection = HaishinKit.Codecs.CodecCapabilities.HlgSelection;

namespace HaishinKit.Codecs;

// A storage format describes which native paths can interoperate, independently of
// the host doing the planning. Vulkan Video uses a separate buffer path.
internal readonly record struct NativeVideoRoutes(VideoSurfaceStorage? Storage)
{
#if WINDOWS
    internal static NativeVideoRoutes Current { get; } = new(OperatingSystem.IsWindows()
        ? VideoSurfaceStorage.DxgiTexture : null);
#else
    internal static NativeVideoRoutes Current { get; } = new(OperatingSystem.IsLinux()
        ? VideoSurfaceStorage.DmaBuf : OperatingSystem.IsMacOS() ? VideoSurfaceStorage.IOSurface : null);
#endif

    internal string? Backend => Storage switch
    {
        VideoSurfaceStorage.DxgiTexture => "media-foundation",
        VideoSurfaceStorage.DmaBuf => "vaapi",
        VideoSurfaceStorage.IOSurface => "video-toolbox",
        _ => null
    };

    // A null selector on DMA-BUF permits decoding but does not select a native encoder.
    internal string? DefaultEncoder => Storage == VideoSurfaceStorage.DmaBuf ? null : Backend;
    private bool SupportsNvidia => Storage is VideoSurfaceStorage.DxgiTexture or VideoSurfaceStorage.DmaBuf;

    internal bool SupportsDecoder(VideoStreamCodec codec, string? backend) =>
        codec is H264AnnexB or HevcAnnexB or Av1 && Backend != null &&
        (backend == null || backend == Backend || SupportsNvidia && backend == "nvdec");

    internal bool SupportsEncoder(VideoStreamCodec codec, string? backend, bool hlg)
    {
        backend ??= DefaultEncoder;
        if (backend == null || backend != Backend && !(SupportsNvidia && backend == "nvenc")) return false;
        return codec switch
        {
            H264AnnexB => !hlg,
            HevcAnnexB => true,
            Av1 => backend is "nvenc" or "vaapi",
            _ => false
        };
    }

    internal int MaxBFrames(VideoStreamCodec codec, string? backend)
    {
        if (codec is not (H264AnnexB or HevcAnnexB) || !SupportsEncoder(codec, backend, hlg: false))
            return 0;
        return backend == "nvenc" ? 4 : 16;
    }
}

// Built-in declarations are shared. HLG retries can reuse an unfinished probe
// for the same codec and backend, scoped to the borrowed device for a DXGI MFT.
// Playback budgets and application registrations remain local to each input.
internal sealed class VideoHardware
{
    internal static VideoHardware Current { get; } = Create(NativeVideoRoutes.Current);
    internal (string Backend, IVideoEncoderFactory Factory)[] Encoders { get; private init; } = [];
    internal (string Backend, IVideoDecoderFactory Factory)[] Decoders { get; private init; } = [];
    internal (string Backend, IVideoEncoderFactory Factory)[] HlgEncoders { get; private init; } = [];
    internal (string Backend, VideoStreamCodec Codec, HlgSelection Selection)[] HlgDecoders { get; private init; } = [];
    private IVideoEncoderFactory? DefaultHevcHlg { get; init; }

    // Public enumeration order is stable. Automatic publishing prefers the platform
    // surface first. Playback prefers that surface before NVDEC and Vulkan Video.
    internal string[] PublishingOrder { get; private init; } = [];

    internal string[] PlaybackOrder { get; private init; } = [];

    private static VideoHardware Create(NativeVideoRoutes routes)
    {
#if WINDOWS
        if (routes is { Storage: VideoSurfaceStorage.DxgiTexture, Backend: { } mf })
        {
            return new()
            {
                PublishingOrder = [mf, "nvenc", "vulkan"],
                PlaybackOrder = [mf, "nvdec", "vulkan"],
                Encoders = [
                    ("nvenc", new MediaFoundation.MediaFoundationNvencEncoderFactory { IncludeAv1 = true }),
                    (mf, new MediaFoundation.MediaFoundationHardwareEncoderFactory()),
                    ("vulkan", new VulkanVideo.VulkanVideoEncoderFactory(inputBt601: true))
                ],
                Decoders = [
                    ("vulkan", new VulkanVideo.VulkanAv1DecoderFactory()),
                    ("nvdec", new NvdecVideoDecoderFactory()),
                    (mf, new GpuPlaybackDecoderFactory(Av1) { RequireHardware = true }),
                    (mf, new GpuPlaybackDecoderFactory(H264AnnexB) { RequireHardware = true }),
                    (mf, new GpuPlaybackDecoderFactory(HevcAnnexB) { RequireHardware = true })
                ],
                DefaultHevcHlg = new MediaFoundation.MediaFoundationHlgEncoderFactory(),
                HlgEncoders = [
                    ("nvenc", new HardwareHlgEncoderFactory("nvenc", HevcAnnexB)),
                    ("nvenc", new HardwareHlgEncoderFactory("nvenc", Av1)),
                    (mf, new MediaFoundation.MediaFoundationHlgEncoderFactory { RequireHardwareMft = true }),
                    ("vulkan", VulkanVideo.VulkanVideoEncoderFactory.HevcHlg)
                ],
                HlgDecoders = HlgDecoderRoutes(
                    (mf, new MediaFoundation.MediaFoundationHlgDecoderFactory(Av1)),
                    (mf, new MediaFoundation.MediaFoundationHlgDecoderFactory(HevcAnnexB)),
                    ("nvdec", new NvdecVideoDecoderFactory(hlg: true)),
                    ("vulkan", new VulkanVideo.VulkanAv1DecoderFactory(hlg: true))
                )
            };
        }
#else
        if (routes is { Storage: VideoSurfaceStorage.DmaBuf, Backend: { } va })
        {
            return new()
            {
                PublishingOrder = [va, "nvenc", "vulkan"],
                PlaybackOrder = [va, "nvdec", "vulkan"],
                Encoders = [
                    ("nvenc", new Linux.LinuxHardwareVideoEncoderFactory("nvenc")),
                    ("vulkan", new VulkanVideo.VulkanVideoEncoderFactory(inputBt601: true)),
                    (va, new Linux.LinuxHardwareVideoEncoderFactory(va))
                ],
                Decoders = [
                    ("vulkan", new VulkanVideo.VulkanAv1DecoderFactory()),
                    ("nvdec", new NvdecVideoDecoderFactory()),
                    (va, new Linux.VaapiVideoDecoderFactory())
                ],
                HlgEncoders = [
                    ("nvenc", new HardwareHlgEncoderFactory("nvenc", HevcAnnexB)),
                    ("nvenc", new HardwareHlgEncoderFactory("nvenc", Av1)),
                    (va, new HardwareHlgEncoderFactory(va, HevcAnnexB)),
                    (va, new HardwareHlgEncoderFactory(va, Av1)),
                    ("vulkan", VulkanVideo.VulkanVideoEncoderFactory.HevcHlg)
                ],
                HlgDecoders = HlgDecoderRoutes(
                    (va, new Linux.VaapiVideoDecoderFactory(hlg: true)),
                    ("nvdec", new NvdecVideoDecoderFactory(hlg: true)),
                    ("vulkan", new VulkanVideo.VulkanAv1DecoderFactory(hlg: true))
                )
            };
        }
        if (routes is { Storage: VideoSurfaceStorage.IOSurface, Backend: { } vt })
        {
            return new()
            {
                PublishingOrder = [vt],
                PlaybackOrder = [vt],
                Encoders = [(vt, new VideoToolbox.VideoToolboxEncoderFactory(requireHardware: true))],
                Decoders = [(vt, new VideoToolbox.VideoToolboxDecoderFactory(requireHardware: true))],
                DefaultHevcHlg = new VideoToolbox.VideoToolboxHlgEncoderFactory(),
                HlgEncoders = [(vt, new VideoToolbox.VideoToolboxHlgEncoderFactory(requireHardware: true))],
                HlgDecoders = HlgDecoderRoutes(
                    (vt, new MacAv1HlgFactory()), (vt, new VideoToolboxHevcHlgDecoder(requireHardware: true)))
            };
        }
#endif
        // Portable net10.0 on Windows has no Media Foundation bindings. Keep the
        // standalone Vulkan routes even when target and runtime OS differ.
        return new()
        {
#if !WINDOWS
            Decoders = OperatingSystem.IsWindows() ? [("vulkan", new VulkanVideo.VulkanAv1DecoderFactory())] : [],
#endif
            PublishingOrder = OperatingSystem.IsWindows() || OperatingSystem.IsLinux() ? ["vulkan"] : [],
            HlgEncoders = OperatingSystem.IsWindows() || OperatingSystem.IsLinux()
                ? [("vulkan", VulkanVideo.VulkanVideoEncoderFactory.HevcHlg)] : []
        };
    }

    // Automatic selection borrows a device per output. Vulkan has its own buffer
    // path and remains eligible even when the output supplies a DXGI device.
    internal IVideoEncoderFactory BindPublishingEncoder(string hardware, VideoStreamCodec codec, bool hlg,
        VideoCodecRegistry source)
    {
#if WINDOWS
        var device = hlg ? source.AutomaticHlgOutput?.SharedDevice : source.PublishingDevice;
        if (device != null && hardware is "media-foundation" or "nvenc")
            return hlg ? BindDxgiHlgEncoder(hardware, codec, device) : BindDxgiSdrEncoder(hardware, device);
#else
        // Keep direct libva as the default for explicit VA-API registrations.
        if (!hlg && hardware == "vaapi")
            return new Linux.LinuxHardwareVideoEncoderFactory(hardware) { PreferDmaBuf = true };
#endif
        return hlg ? BindHlgEncoder(codec, hardware)! : BindSdrEncoder(hardware);
    }

    internal IVideoEncoderFactory BindSdrEncoder(string hardware) =>
        Encoders.FirstOrDefault(entry => entry.Backend == hardware).Factory
            ?? throw new PlatformNotSupportedException($"Hardware encoder '{hardware}' is not defined on this target.");

    internal IVideoEncoderFactory? BindHlgEncoder(VideoStreamCodec codec, string? hardware)
    {
        var factory = FindHlgEncoder(codec, hardware);
        // An automatic output can still start on a GPU without a standard P010 encoder.
        if (factory == null && (hardware != null || !HlgEncoders.Any(entry => entry.Factory.Codecs.Contains(codec))))
            throw new NotSupportedException($"HLG output is unavailable for {codec} on this platform.");
        return factory;
    }

#if WINDOWS
    internal static IVideoEncoderFactory BindDxgiSdrEncoder(string hardware, DxgiVideoDevice device) =>
        hardware switch
        {
            "media-foundation" => new MediaFoundation.MediaFoundationHardwareEncoderFactory(device),
            "nvenc" => new MediaFoundation.MediaFoundationNvencEncoderFactory(device, includeH264AndHevc: true),
            _ => throw new NotSupportedException($"Hardware encoder '{hardware}' does not support DXGI input.")
        };

    internal static IVideoEncoderFactory BindDxgiHlgEncoder(string hardware, VideoStreamCodec codec, DxgiVideoDevice device) =>
        (hardware, codec) switch
        {
            ("media-foundation", HevcAnnexB) =>
                new MediaFoundation.MediaFoundationHlgEncoderFactory(device) { RequireHardwareMft = true },
            ("nvenc", HevcAnnexB or Av1) =>
                new HardwareHlgEncoderFactory(hardware, codec) { Device = device ?? throw new ArgumentNullException(nameof(device)) },
            _ => throw new NotSupportedException($"Unsupported DXGI HLG encoder: {hardware}/{codec}.")
        };

    // Only the receiver's shared HEVC output allows a host-only MFT at startup.
    internal static IVideoEncoderFactory BindReceiverHlgEncoder(DxgiVideoDevice device) =>
        new MediaFoundation.MediaFoundationHlgEncoderFactory(device, allowHostFallback: true);
#endif

    internal IVideoDecoderFactory BindSdrDecoder(string hardware, VideoStreamCodec codec, int? budget,
        VideoCodecRegistry? automatic = null)
    {
        var factory = Decoders.FirstOrDefault(entry =>
            entry.Backend == hardware && entry.Factory.Codecs.Contains(codec)).Factory;
        if (factory == null)
        {
            if (!Decoders.Any(entry => entry.Backend == hardware))
                throw new PlatformNotSupportedException($"Hardware decoder '{hardware}' is not defined on this target.");
            throw new NotSupportedException($"Hardware decoder '{hardware}' does not support {codec}.");
        }
        // Explicit selections without a budget keep the declared factory's defaults.
        if (automatic == null && budget == null) return factory;
        if (factory is VulkanVideo.VulkanAv1DecoderFactory)
            return new VulkanVideo.VulkanAv1DecoderFactory { MaximumRetainedBytes = budget };
#if WINDOWS
        var device = automatic?.SdrPlaybackDevice;
        if (codec == Av1) device = automatic?.Av1PlaybackDevice ?? device;
        if (factory is NvdecVideoDecoderFactory)
            return device == null ? factory
                : new NvdecVideoDecoderFactory { Device = device, MaximumRetainedBytes = budget ?? 0 };
        // Automatic DXGI keeps just the latest picture unless the caller supplies a budget.
        if (factory is GpuPlaybackDecoderFactory)
            return device != null
                ? new GpuPlaybackDecoderFactory(codec, device) { MaximumRetainedBytes = budget ?? 1, RequireHardware = true }
                : new GpuPlaybackDecoderFactory(codec) { MaximumRetainedBytes = budget ?? 1, RequireHardware = true };
#else
        if (budget is not int limit) return factory;
        if (factory is NvdecVideoDecoderFactory)
            return new NvdecVideoDecoderFactory { MaximumRetainedBytes = limit };
        if (factory is Linux.VaapiVideoDecoderFactory)
            return new GpuPlaybackDecoderFactory(codec) { MaximumRetainedBytes = limit, RequireHardware = automatic == null };
        // A retention budget prefers GPU images. Keep the hardware host route on older AVC/HEVC bridges.
        if (factory is VideoToolbox.VideoToolboxDecoderFactory &&
            (codec == Av1 || VideoToolbox.VideoToolboxDecoderFactory.CanOutputSurfaces()) && AppleVideoFrame.IsSupported)
            return new GpuPlaybackDecoderFactory(codec) { MaximumRetainedBytes = limit, RequireHardware = true };
#endif
        return factory;
    }

    // Each backend/codec pair owns one in-flight probe. Frame retention and borrowed
    // devices belong to the input and must never change that shared declaration.
    private static (string Backend, VideoStreamCodec Codec, HlgSelection Selection)[] HlgDecoderRoutes(
        params (string Backend, IVideoDecoderFactory Factory)[] routes) =>
        routes.SelectMany(route => route.Factory.Codecs.Select(codec =>
            (route.Backend, codec, new HlgSelection(route.Factory, codec)))).ToArray();

    internal HlgSelection BindAutomaticHlgDecoder(string hardware, VideoStreamCodec codec, VideoCodecRegistry source)
    {
        int budget = source.HlgMaximumRetainedBytes;
#if WINDOWS
        if (source.HlgPlaybackDevice is { } device && hardware is "media-foundation" or "nvdec")
            return BindDxgiHlgDecoder(hardware, codec, device, budget);
#endif
        return BindHlgDecoder(hardware, codec, budget);
    }

    internal HlgSelection BindHlgDecoder(string hardware, VideoStreamCodec codec, int? budget)
    {
        var selection = HlgDecoders.FirstOrDefault(route => route.Backend == hardware && route.Codec == codec).Selection
            ?? throw new NotSupportedException($"No {hardware} HLG decoder for {codec} on this platform.");
        if (budget is not int limit) return selection;
        return selection.Factory switch
        {
            VulkanVideo.VulkanAv1DecoderFactory => selection.WithGpuFrames(limit,
                new VulkanVideo.VulkanAv1DecoderFactory(hlg: true) { MaximumRetainedBytes = limit }),
#if WINDOWS
            // Windows NVDEC needs a shared DXGI device for native output.
            MediaFoundation.MediaFoundationHlgDecoderFactory => selection.WithGpuFrames(limit),
#else
            NvdecVideoDecoderFactory => selection.WithGpuFrames(limit,
                new NvdecVideoDecoderFactory(hlg: true) { MaximumRetainedBytes = limit }),
            Linux.VaapiVideoDecoderFactory or VideoToolboxHevcHlgDecoder or MacAv1HlgFactory =>
                selection.WithGpuFrames(limit),
#endif
            _ => selection
        };
    }

#if WINDOWS
    // MF probes the borrowed D3D11 device. A cancelled startup can leave its MFT
    // probe running, so share it only with retries on the same device and codec.
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<DxgiVideoDevice, HlgSelection>
        dxgiAv1HlgSelections = new(), dxgiHevcHlgSelections = new();

    internal HlgSelection BindDxgiHlgDecoder(string hardware, VideoStreamCodec codec, DxgiVideoDevice device, int budget)
    {
        if (hardware == "nvdec")
        {
            // NVDEC probes CUDA independently of the D3D11 device used for playback.
            var factory = new NvdecVideoDecoderFactory(hlg: true) { Device = device, MaximumRetainedBytes = budget };
            if (!factory.Codecs.Contains(codec)) throw new NotSupportedException($"Unsupported NVDEC playback codec: {codec}.");
            return BindHlgDecoder(hardware, codec, null).WithGpuFrames(budget, factory);
        }
        if (hardware != "media-foundation") throw new NotSupportedException($"Unsupported DXGI HLG decoder: {hardware}.");
        var selections = codec switch
        {
            Av1 => dxgiAv1HlgSelections,
            HevcAnnexB => dxgiHevcHlgSelections,
            _ => throw new NotSupportedException("Expected HEVC or AV1 Main10.")
        };
        return selections.GetValue(device, shared =>
            new HlgSelection(new MediaFoundation.MediaFoundationHlgDecoderFactory(codec, shared), codec))
            .WithGpuFrames(budget);
    }
#endif

    internal IVideoEncoderFactory? FindHlgEncoder(VideoStreamCodec codec, string? hardware)
    {
        if (hardware == null)
            return codec switch
            {
                HevcAnnexB => DefaultHevcHlg,
                Av1 => SoftwareVideoCodecs.HlgEncoder(codec),
                _ => null
            };
        foreach (var entry in HlgEncoders)
            if (entry.Backend == hardware && entry.Factory.Codecs.Contains(codec)) return entry.Factory;
        return null;
    }

#if !WINDOWS
    internal sealed class MacAv1HlgFactory : IVideoDecoderFactory
    {
        public string Identifier => "video-toolbox-av1-hlg";
        public IReadOnlyCollection<VideoStreamCodec> Codecs => [VideoStreamCodec.Av1];
        public bool IsAvailable(VideoStreamCodec codec) => codec == VideoStreamCodec.Av1 &&
            VideoToolbox.VideoToolboxAv1Decoder.IsHardwareSupported;
        public IVideoDecoder Create(VideoStreamCodec codec, VideoDecoderOutput output) => codec == VideoStreamCodec.Av1
            ? new VideoToolbox.VideoToolboxAv1Decoder(output, hlg: true, requireHardware: true)
            : throw new NotSupportedException("AV1 HLG hardware decoding is unavailable.");
    }
#endif
}
