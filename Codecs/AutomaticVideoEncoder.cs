using HaishinKit.Mixer.Graphics;
using HaishinKit.Streaming;

namespace HaishinKit.Codecs;

public sealed partial class VideoCodecRegistry
{
    // Only the default P010 output opts in. An explicit registry must never fall
    // through to an SDR hardware encoder for the same codec.
    internal bool IsHlgOutput { get; set; }
    internal HlgVideoOutput? AutomaticHlgOutput { get; set; }
    internal bool CanSelectHardware(VideoStreamCodec codec) =>
        AutomaticHlgOutput is { } hlg ? hlg.Codec == codec : !encoders.RegisteredCodecs.Contains(codec);

#if WINDOWS
    /// <summary>Optional borrowed D3D11 device for automatic publishing. Keep alive until disposal.</summary>
    public DxgiVideoDevice? PublishingDevice { get; init; }
#endif
}

public static partial class CodecCapabilities
{
    // Preserve native mixer surfaces first, then try the vendor and Vulkan bridges.
    // Each output chooses independently, before the transport is created.
    private static readonly string[] PublishingOrder = OperatingSystem.IsWindows()
        ? ["media-foundation", "nvenc", "vulkan"] : OperatingSystem.IsLinux()
        ? ["vaapi", "nvenc", "vulkan"] : OperatingSystem.IsMacOS() ? ["video-toolbox"] : [];

    /// <summary>Controls for automatic mixer publishing. A GPU-only route may be
    /// available even without a standard encoder. Probe the host before publishing.</summary>
    public static VideoEncoderOptions? GetPublishingEncoderOptions(VideoStreamCodec codec, bool hlg = false)
    {
        // On Linux the NVENC level range includes all OpenH264 and VA-API levels
        // plus AVC 6.0–6.2. Reordering still requires an explicitly pinned GPU.
        if (!hlg && OperatingSystem.IsLinux() && codec == VideoStreamCodec.H264AnnexB &&
            GetVideoEncoderOptions(codec, "nvenc") is { } nvenc)
            return nvenc with { MaxBFrames = 0 };
        var standard = hlg ? GetHlgVideoEncoderOptions(codec) : GetVideoEncoderOptions(codec);
        if (standard != null) return standard;
        foreach (var backend in PublishingOrder)
        {
            var options = hlg ? GetHlgVideoEncoderOptions(codec, backend) : GetVideoEncoderOptions(codec, backend);
            // Reordering requires an explicit factory. Automatic selection never uses it.
            if (options != null) return options with { MaxBFrames = 0 };
        }
        return null;
    }

    /// <summary>Eligible GPU backends in automatic publication order. The driver and
    /// native libraries are checked at startup. Explicit B-frame routes stay pinned.</summary>
    public static IEnumerable<string> GetPublishingHardware(VideoStreamCodec codec,
        VideoEncoderSettings settings, bool hlg = false)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.MaxBFrames != 0) yield break;
        foreach (var backend in PublishingOrder)
        {
            var options = hlg ? GetHlgVideoEncoderOptions(codec, backend) : GetVideoEncoderOptions(codec, backend);
            if (options?.SupportsOverrides(settings) == true) yield return backend;
        }
    }

    private static VideoCodecRegistry Candidate(VideoCodecRegistry source, VideoStreamCodec codec,
        string backend, bool hlg)
    {
        if (hlg)
        {
            var registry = new VideoCodecRegistry();
            var factory = HlgVideoOutput.FindFactory(codec, backend)!;
#if WINDOWS
            if (source.AutomaticHlgOutput?.SharedDevice is { } device)
            {
                if (backend == "media-foundation")
                    factory = new MediaFoundation.MediaFoundationHlgEncoderFactory(device) { RequireHardwareMft = true };
                else if (backend == "nvenc")
                    factory = new HardwareHlgEncoderFactory(backend, codec) { Device = device };
            }
#endif
            registry.RegisterEncoder(new RequiredHardware(factory, codec));
            return registry;
        }
#if WINDOWS
        if (source.PublishingDevice is { } shared && backend is "media-foundation" or "nvenc")
            return CreateHardwareRegistry(backend, codec, shared);
#else
        if (backend == "vaapi")
            return CreateHardwareRegistry(backend, codec, new Linux.LinuxHardwareVideoEncoderFactory(backend) { PreferDmaBuf = true });
#endif
        return CreateHardwareRegistry(backend, codec);
    }

    internal static IVideoEncoder? TryOpenPublishingHardware(VideoCodecRegistry source,
        VideoStreamCodec codec, VideoEncoderSettings settings, bool hlg, CancellationToken cancellation,
        out string? selected, out byte[]? configuration, out byte[]? liveHeader)
    {
        selected = null;
        configuration = liveHeader = null;
        foreach (var backend in GetPublishingHardware(codec, settings, hlg))
        {
            cancellation.ThrowIfCancellationRequested();
            try
            {
                var candidate = Candidate(source, codec, backend, hlg);
                byte[]? header = null;
                // Probe and close before opening the live session. A second concurrent
                // session can exhaust a device's encoder limit. Keep WHIP SPS/PPS.
                if (codec == VideoStreamCodec.H264AnnexB)
                    header = H264Configuration.Read(settings, candidate, null, requirePicture: true);
                // HardwareHlgEncoderFactory already encodes a disposable picture
                // for av1C and checks Main10, transfer and dimensions before open.
                else if (!hlg || codec != VideoStreamCodec.Av1)
                {
                    using var probe = candidate.CreateEncoder(codec, settings);
                    if (hlg)
                    {
                        var packets = probe.Encode(HlgVideoOutput.BlackFrame(settings), 0, TimeSpan.TicksPerSecond / settings.FrameRate);
                        if (!packets.Concat(probe.Drain()).Any(packet => packet.IsKeyFrame == true && packet.Data.Length > 0))
                            continue;
                    }
                    else CheckFirstPicture(probe, settings);
                }
                cancellation.ThrowIfCancellationRequested();
                var encoder = candidate.CreateEncoder(codec, settings);
                try
                {
                    // VideoToolbox synthesizes an initial AVC header with a second
                    // encoder. We already have SPS/PPS from the identical probe.
                    var sequence = backend == "video-toolbox" && header != null ? header : encoder.ReadSequenceHeader();
                    cancellation.ThrowIfCancellationRequested();
                    liveHeader = sequence;
                    selected = backend;
                    configuration = header;
                    return encoder;
                }
                catch { encoder.Dispose(); throw; }
            }
            catch (Exception error) when (GpuVideoCapabilities.Recoverable(error) ||
                error is TypeInitializationException { InnerException: { } inner } && GpuVideoCapabilities.Recoverable(inner))
            {
                System.Diagnostics.Trace.TraceInformation("Skipping {0} for {1} at startup ({2}).",
                    backend, codec, error.GetType().Name);
            }
        }
        cancellation.ThrowIfCancellationRequested();
        return null;
    }

    /// <summary>Checks the automatic publishing path on a worker thread, without
    /// connecting. Hardware is null for the standard or application-provided route.
    /// A live session checks again, since device availability can change.</summary>
    public static CodecProbeResult ProbePublishingEncoder(VideoStreamCodec codec, VideoEncoderSettings settings,
        bool hlg, out string? hardware)
    {
        string? selected = null;
        var result = Probe(() =>
        {
            var source = VideoCodecRegistry.Shared;
            if (hlg || source.CanSelectHardware(codec))
            {
                using var encoder = TryOpenPublishingHardware(source, codec, settings, hlg, default, out selected, out _, out _);
                if (encoder != null) return;
            }
            var fallback = hlg ? HlgVideoOutput.ProbeEncoder(codec, settings) : ProbeEncoder(codec, settings);
            if (!fallback.Available) throw fallback.Error!;
        });
        hardware = selected;
        return result;
    }
}
