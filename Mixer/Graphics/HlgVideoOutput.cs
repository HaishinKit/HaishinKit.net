using HaishinKit.Codecs;
using HaishinKit.Mixer.Video;
using HaishinKit.Streaming;

namespace HaishinKit.Mixer.Graphics;

/// <summary>Composes P010 for one AV1 or HEVC Main10 HLG destination using native images, Vulkan or the CPU.</summary>
/// <remarks>Use on the destination's encoder worker. The caller owns this output and any encoder
/// created from its registry. Default AV1 requires the hkaom bridge. HEVC requires a Main10 encoder
/// through Media Foundation, NVENC, VA-API, Vulkan Video or VideoToolbox. Composition fallback never changes the codec.</remarks>
public sealed partial class HlgVideoOutput : IDisposable
{
    readonly int width, height;
    readonly int p010ByteCount;
    byte[]? p010;
    public VideoStreamCodec Codec { get; }

    /// <summary>Pass this registry to MediaMixerOutput with the matching codec and dimensions.</summary>
    public VideoCodecRegistry Registry { get; } = new();

    /// <summary>The compositor owned by this output. Its active backend may change in automatic mode.</summary>
    public VideoCompositor Compositor { get; }

    /// <summary>Creates an AV1 output with automatic composition.</summary>
    public HlgVideoOutput(int width, int height) : this(width, height, VideoCompositorMode.Auto) { }

    /// <summary>Creates an AV1 output with the specified composition mode.</summary>
    public HlgVideoOutput(int width, int height, VideoCompositorMode mode)
        : this(width, height, VideoStreamCodec.Av1, mode) { }

    /// <summary>Creates a P010 output. Encoder creation is deferred until publishing starts.</summary>
    public HlgVideoOutput(int width, int height, VideoStreamCodec codec, VideoCompositorMode mode)
        : this(width, height, codec, mode, null) { }

    /// <summary>Creates a P010 output with an explicit encoder. See CodecCapabilities.HlgEncoders for explicit choices.
    /// A null selector allows GPU preference at publication startup. Explicit choices never fall back to another encoder.</summary>
    public HlgVideoOutput(int width, int height, VideoStreamCodec codec, VideoCompositorMode mode, string? hardware)
        : this(VideoHardware.Current.BindHlgEncoder(codec, hardware), width, height, codec, mode)
    {
        if (hardware == null) Registry.AutomaticHlgOutput = this;
    }

    /// <summary>Use automatic native composition with CPU fallback on hosts without a Vulkan loader.
    /// Disabling Vulkan is only valid for Auto or CPU mode.</summary>
    public HlgVideoOutput(int width, int height, VideoStreamCodec codec, VideoCompositorMode mode, string? hardware, bool enableVulkan)
        : this(VideoHardware.Current.BindHlgEncoder(codec, hardware), width, height, codec, mode, enableVulkan)
    {
        if (hardware == null) Registry.AutomaticHlgOutput = this;
    }

#if WINDOWS
    internal DxgiVideoDevice? SharedDevice => uploadDevice;

    /// <summary>Use a shared D3D11 device for automatic selection, HEVC Media Foundation or HEVC/AV1 NVENC.
    /// Only the NVENC route can fall back to packed NVENC input.
    /// The caller owns the device and must keep it alive for the life of the encoder.</summary>
    public HlgVideoOutput(int width, int height, VideoStreamCodec codec, VideoCompositorMode mode,
        string? hardware, DxgiVideoDevice device)
        : this(hardware == null ? VideoHardware.Current.BindHlgEncoder(codec, null)
            : VideoHardware.BindDxgiHlgEncoder(hardware, codec, device), width, height, codec, mode)
    {
        uploadDevice = device ?? throw new ArgumentNullException(nameof(device));
        if (hardware == null) Registry.AutomaticHlgOutput = this;
    }

    /// <summary>Use the receiver's shared device for HEVC Main10. A host-only MFT
    /// can still consume the original packed P010 frames when direct input is unavailable.</summary>
    public HlgVideoOutput(int width, int height, VideoCompositorMode mode, DxgiVideoDevice device)
        : this(VideoHardware.BindReceiverHlgEncoder(device), width, height, VideoStreamCodec.HevcAnnexB, mode)
    {
        uploadDevice = device;
        Registry.AutomaticHlgOutput = this;
    }
#endif

    HlgVideoOutput(IVideoEncoderFactory? factory, int width, int height, VideoStreamCodec codec, VideoCompositorMode mode, bool enableVulkan = true)
    {
        if (!enableVulkan && mode == VideoCompositorMode.Vulkan)
            throw new ArgumentException("Vulkan is required in explicit Vulkan mode.", nameof(enableVulkan));
        Codec = codec;
        vulkanEncoder = factory == Codecs.VulkanVideo.VulkanVideoEncoderFactory.HevcHlg;
        Registry.IsHlgOutput = true;
        // A GPU may still be selected at publishing startup when a software fallback
        // isn't installed. An HLG registry must never fall through to SDR defaults.
        if (factory != null) Registry.RegisterEncoder(factory);
        else Registry.DeferredHlgCodec = codec;
        this.width = width;
        this.height = height;
        p010ByteCount = checked(Nv12Size.ByteCount(width, height) * 2);
        Compositor = new VideoCompositor(mode, hlg: true, enableVulkan);
    }

    // Direct GPU submissions can bypass packed composition for the entire session.
    byte[] PackedBuffer => p010 ??= new byte[p010ByteCount];

    /// <summary>Returns the output's reusable P010 buffer. Consume or copy it before the next call.</summary>
    public byte[] Compose(ReadOnlySpan<VideoLayer> layers)
    {
        var buffer = PackedBuffer;
        Compositor.ComposeHlg(width, height, layers, buffer);
        return buffer;
    }

    /// <summary>Let SendHlg forward a native P010 image, including native scene
    /// composition in Auto mode. The encoder can decline and request packed P010.</summary>
    public bool PreferGpuFrames { get; init; }

    internal int Width => width;
    internal int Height => height;

    /// <summary>Uses the completed P010 surface on this output worker without staging a mapped GPU frame.</summary>
    public void ComposeSurface<T>(ReadOnlySpan<VideoLayer> layers, T state, Action<T, VideoSurface> consume) =>
        Compositor.ComposeSurface(width, height, layers, PackedBuffer, state, consume);

    public void Dispose()
    {
        Compositor.Dispose();
#if !WINDOWS
        ReleaseUploads();
#endif
    }

    /// <summary>Tests one black P010 keyframe on a worker thread, independently of the compositor.</summary>
    public static CodecProbeResult ProbeEncoder(VideoStreamCodec codec, VideoEncoderSettings settings) =>
        ProbeEncoder(codec, settings, null);

    /// <summary>Encodes a P010 test frame on the requested HLG route without opening a transport.</summary>
    public static CodecProbeResult ProbeEncoder(VideoStreamCodec codec, VideoEncoderSettings settings, string? hardware) =>
        CodecCapabilities.Probe(() =>
        {
            ArgumentNullException.ThrowIfNull(settings);
            if (CodecCapabilities.GetHlgVideoEncoderOptions(codec, hardware)?.SupportsOverrides(settings) != true)
                throw new NotSupportedException("Unsupported HLG codec or encoder overrides.");
            var factory = VideoHardware.Current.FindHlgEncoder(codec, hardware)!;
            if (factory is HardwareHlgEncoderFactory gpu && codec == VideoStreamCodec.Av1)
            {
                gpu.ProbeAv1(settings);
                return;
            }
            using var probe = factory.Create(codec, settings);
            CodecCapabilities.CheckFirstPicture(probe, settings, hlg: true);
        });

    internal static byte[] BlackFrame(VideoEncoderSettings settings)
    {
        var black = new byte[checked(settings.Width * settings.Height * 3)];
        var words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ushort>(black.AsSpan());
        int size = settings.Width * settings.Height;
        words[..size].Fill(64 << 6);
        words[size..].Fill(512 << 6);
        return black;
    }
}
