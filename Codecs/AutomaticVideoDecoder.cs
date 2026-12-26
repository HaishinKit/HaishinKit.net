#if WINDOWS
using HaishinKit.Interop.MediaFoundation;
#endif
using HaishinKit.Mixer.Graphics;
using HaishinKit.Mixer.Screens;
using HaishinKit.Playback;
using HaishinKit.Streaming;

namespace HaishinKit.Codecs;

public static partial class CodecCapabilities
{
    /// <summary>Hardware selectors in automatic playback order, before standard fallback.
    /// This only checks the target and format. No driver or device is opened.</summary>
    public static IEnumerable<string> GetPlaybackHardware(VideoStreamCodec codec, bool hlg = false)
    {
        var routes = hlg ? HlgHardwareDecoders : HardwareDecoders;
        foreach (var backend in VideoHardware.Current.PlaybackOrder)
            if (routes.Contains((backend, codec))) yield return backend;
    }
}

public sealed partial class VideoCodecRegistry
{
    /// <summary>Optional observer for automatic SDR and HLG playback decisions, including startup retries
    /// and resets. Use a separate registry per input to correlate reports. Explicit factories bypass it.</summary>
    /// <remarks>Report runs on the decoder thread. Do not block or reenter the decoder. A candidate can
    /// change before the first picture. The standard route is reported before opening it so that
    /// failures remain visible even if it cannot open. On macOS, AV1 SDR can decide per sequence.</remarks>
    public IProgress<VideoCodecSelection>? DecoderSelectionProgress { get; init; }

    /// <summary>Optional native frame budget for automatic H.264, HEVC and AV1 SDR playback.
    /// Measured in packed bytes. Null requests host playback (DXGI retains only the latest frame).</summary>
    public int? SdrMaximumRetainedBytes
    {
        get;
        init => field = value is <= 0 ? throw new ArgumentOutOfRangeException(nameof(value)) : value;
    }

    /// <summary>Override SdrMaximumRetainedBytes for automatic AV1 SDR playback.</summary>
    public int? Av1MaximumRetainedBytes
    {
        get;
        init => field = value is <= 0 ? throw new ArgumentOutOfRangeException(nameof(value)) : value;
    }

#if WINDOWS
    /// <summary>Borrowed D3D11 device for automatic SDR playback. Keep alive until playback ends.</summary>
    public DxgiVideoDevice? SdrPlaybackDevice { get; init; }

    /// <summary>Override SdrPlaybackDevice for automatic AV1 playback.</summary>
    public DxgiVideoDevice? Av1PlaybackDevice { get; init; }
#endif

    private int? SdrBudget(VideoStreamCodec codec) =>
        codec == VideoStreamCodec.Av1 ? Av1MaximumRetainedBytes ?? SdrMaximumRetainedBytes : SdrMaximumRetainedBytes;

    // Build fresh device-bound factories. Never run an availability probe before Create.
    private (string Backend, IVideoDecoderFactory Factory)[] PlaybackCandidates(VideoStreamCodec codec, bool hlg)
    {
        var candidates = new List<(string, IVideoDecoderFactory)>(3);
        foreach (var backend in CodecCapabilities.GetPlaybackHardware(codec, hlg))
        {
            var factory = hlg ? VideoHardware.Current.BindAutomaticHlgDecoder(backend, codec, this)
                : VideoHardware.Current.BindSdrDecoder(backend, codec, SdrBudget(codec), automatic: this);
            candidates.Add((backend, factory));
        }
        return candidates.ToArray();
    }

    // Probe only for negotiation. Registered and standard decoders can avoid opening a GPU session.
    internal (bool Avc, bool Hevc, bool Vp8, bool Vp9, bool Av1) ProbeSdrDecoders(bool useVulkanAv1)
    {
#if !WINDOWS
        bool? videoToolbox = null;
#endif
        bool HasAnnexBDecoder(VideoStreamCodec codec)
        {
            if (HasRegisteredDecoder(codec)) return true;
#if WINDOWS
            if (OperatingSystem.IsWindows() && (codec == VideoStreamCodec.H264AnnexB || Mf.HasHevcDecoder()))
                return true;
#else
            if (SoftwareVideoCodecs.CanDecode(codec) ||
                (videoToolbox ??= VideoToolbox.VideoToolboxDecoderFactory.IsLibraryAvailable()))
                return true;
#endif
            return HasAutomaticHardware(codec);
        }

        bool avc = HasAnnexBDecoder(VideoStreamCodec.H264AnnexB);
        bool hevc = HasAnnexBDecoder(VideoStreamCodec.HevcAnnexB);
#if WINDOWS
        bool av1 = useVulkanAv1 ? VulkanVideo.VulkanAv1Decoder.IsLibraryAvailable() :
            SoftwareVideoCodecs.CanDecode(VideoStreamCodec.Av1);
#else
        // Portable inputs verify explicit Vulkan during startup.
        bool av1 = useVulkanAv1 || VideoToolbox.VideoToolboxAv1Decoder.IsHardwareSupported ||
            SoftwareVideoCodecs.CanDecode(VideoStreamCodec.Av1);
#endif
        // libvpx covers both formats. Application registrations can supply either one.
        bool vpx = SoftwareVideoCodecs.CanDecode(VideoStreamCodec.Vp9);
        bool vp8 = HasRegisteredDecoder(VideoStreamCodec.Vp8) || vpx;
        bool vp9 = HasRegisteredDecoder(VideoStreamCodec.Vp9) || vpx;

        if (!av1 && !useVulkanAv1)
            av1 = HasRegisteredDecoder(VideoStreamCodec.Av1) || HasAutomaticAv1Hardware();
        return (avc, hevc, vp8, vp9, av1);
    }

    // Older HaishinKit.Streaming.Rtmp assemblies call these three methods directly
    // when NuGet upgrades only the base SDK.
    internal bool HasAutomaticAv1Hardware()
    {
#if !WINDOWS
        // macOS defers AV1 session creation to the first sequence header. Building a retained
        // playback factory here would initialize Metal and lock device selection during negotiation.
        if (OperatingSystem.IsMacOS()) return VideoToolbox.VideoToolboxAv1Decoder.IsHardwareSupported;
#endif
        return HasAutomaticHardware(VideoStreamCodec.Av1);
    }

    internal bool HasAutomaticAvcHardware() => HasAutomaticHardware(VideoStreamCodec.H264AnnexB);
    internal bool HasAutomaticHevcHardware() => HasAutomaticHardware(VideoStreamCodec.HevcAnnexB);

    private bool HasAutomaticHardware(VideoStreamCodec codec)
    {
#if !WINDOWS
        // VideoToolbox can deliver host frames. Check that route without binding
        // Metal for a retention budget or opening a partially installed decoder.
        if (OperatingSystem.IsMacOS() && codec is VideoStreamCodec.H264AnnexB or VideoStreamCodec.HevcAnnexB)
        {
            try { return VideoToolbox.VideoToolboxDecoderFactory.IsHardwarePlaybackAvailable(codec, surfaces: false); }
            catch (Exception error) when (AutomaticVideoDecoder.Unavailable(error)) { return false; }
        }
#endif
        foreach (var (backend, candidate) in PlaybackCandidates(codec, hlg: false))
        {
            try
            {
#if !WINDOWS
                if (codec is VideoStreamCodec.H264AnnexB or VideoStreamCodec.HevcAnnexB)
                {
                    if (backend == "vaapi" && !Linux.VaapiVideoDecoderFactory.CanOpenPlayback()) continue;
                    if (backend == "nvdec" && !NvdecVideoDecoderFactory.HasPlaybackBridge()) continue;
                }
#endif
                // The playback adapter's availability check alone does not open a VA-API session.
                using var probe = candidate.Create(codec, static (_, _, _) => { });
                return true;
            }
            catch (Exception error) when (AutomaticVideoDecoder.Unavailable(error)) { }
        }
        return false;
    }

    private static IVideoDecoder SoftwareAv1(VideoDecoderOutput output)
    {
        var factory = SoftwareVideoCodecs.Decoder(VideoStreamCodec.Av1);
        if (factory?.IsAvailable(VideoStreamCodec.Av1) != true)
            throw new NotSupportedException("AV1 software playback requires HaishinKit.Codecs.Aom and its native library.");
        return factory.Create(VideoStreamCodec.Av1, output);
    }
}

// A decoder may delay its first output until later access units or drain. Keep just
// that startup prefix for replay. Once a callback occurs the backend is committed,
// even if the consumer throws. Never start another decoder on a dependent picture.
internal sealed class AutomaticVideoDecoder : ICancellableVideoDecoder
{
    private readonly VideoStreamCodec codec;
    private readonly (string Backend, IVideoDecoderFactory Factory)[] hardware;
    private readonly IProgress<VideoCodecSelection>? progress;
    private VideoCodecSelection selection;
    private readonly Func<VideoDecoderOutput, IVideoDecoder> software;
    private readonly VideoDecoderOutput output;
    private IVideoDecoder? decoder;
    private int next, startupBytes;
    private List<(byte[] Data, TimeSpan Pts, TimeSpan? Dts)>? startup;
    private bool drained, disposed;
    private AvcParameterSets avc;
    private bool resumeAvc;

    internal AutomaticVideoDecoder(VideoStreamCodec codec, (string Backend, IVideoDecoderFactory Factory)[] hardware,
        Func<VideoDecoderOutput, IVideoDecoder> software, VideoDecoderOutput output, bool hlg,
        IProgress<VideoCodecSelection>? progress)
    {
        this.codec = codec;
        this.hardware = hardware;
        this.progress = progress;
        selection = new(codec, hlg);
        this.software = software;
        this.output = output;
        OpenNext();
    }

    internal string? Provider => selection.Backend is { } backend ? CodecCapabilities.HardwareProviderName(backend) : null;
    internal static bool Unavailable(Exception error) =>
        GpuVideoCapabilities.Recoverable(error) || error is InvalidDataException;

    private void Deliver(ScreenFrame frame, TimeSpan pts, TimeSpan duration)
    {
        startup = null;
        output(frame, pts, duration);
    }

    // Only built-in decoders that fill the entire buffer may transfer ownership.
    // Unwrap just our own single-cast callback. Other outputs can retain the frame.
    internal readonly struct HostOutput
    {
        private readonly VideoDecoderOutput? output;
        private readonly AutomaticVideoDecoder? automatic;
        private readonly DecodedMediaPlayback? receiver;
        private readonly bool hlg;
        private readonly Func<int, byte[]>? gpuRent;

        internal HostOutput(VideoDecoderOutput? output)
        {
            if (GpuPlaybackDecoderFactory.BindHost(output) is { } gpu)
            {
                (gpuRent, this.output) = gpu;
                return;
            }
            this.output = output;
            if (output?.Target is AutomaticVideoDecoder decoder && output == decoder.Deliver)
                automatic = decoder;
            (receiver, hlg) = DecodedMediaPlayback.HostReceiver(automatic?.output ?? output);
        }

        internal byte[] Rent(int length) => receiver?.RentPicture(length) ?? gpuRent?.Invoke(length) ?? new byte[length];

        internal unsafe ScreenFrame Pack420(int width, int height, byte** planes, int* strides,
            bool fullRange, bool bt709) =>
            Mixer.Video.Nv12Color.Pack420(width, height, planes, strides, fullRange, bt709, this);

        internal void Deliver(ScreenFrame frame, TimeSpan pts, TimeSpan duration)
        {
            if (receiver == null)
            {
                output!(frame, pts, duration);
                return;
            }
            // Commit before invoking playback observers, just like Deliver above.
            if (automatic != null) automatic.startup = null;
            if (hlg) receiver.EnqueueHlgVideo(frame, pts, duration, transfer: true);
            else receiver.AddOwnedVideo(frame, pts, duration);
        }
    }

    private void OpenNext()
    {
        while (next < hardware.Length)
        {
            var (backend, factory) = hardware[next++];
            try { decoder = factory.Create(codec, Deliver); }
            catch (Exception error) when (Unavailable(error))
            {
                selection = selection.Reject(backend, error);
                continue;
            }
            startup ??= [];
            selection = selection.Select(backend);
            selection.Report(progress);
            return;
        }
        startup = null;
        selection.Report(progress);
        // Pass through the original callback so playback can rent and return host buffers.
        decoder = software(output);
    }

    private bool ReplaceAndReplay(Exception failure, CancellationToken cancellation = default)
    {
        var prefix = startup!;
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            selection = selection.Reject(selection.Backend!, failure);
            Release();
            OpenNext();
            var active = decoder!;
            try
            {
                foreach (var packet in prefix)
                {
                    cancellation.ThrowIfCancellationRequested();
                    active.Push(packet.Data, packet.Pts, packet.Dts);
                    if (decoder != active) return false; // Reset/disposed in the callback.
                }
                return true;
            }
            catch (Exception error) when (CanRetry(active, error)) { failure = error; }
        }
    }

    private bool CanRetry(IVideoDecoder active, Exception error) =>
        decoder == active && startup != null && Unavailable(error);

    public void Push(ReadOnlySpan<byte> data, TimeSpan presentationTime, TimeSpan? decodeTime = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (drained) throw new InvalidOperationException("Reset the drained decoder before providing input.");
        if (data.IsEmpty) throw new ArgumentException("Expected a video access unit.", nameof(data));
        if (codec == VideoStreamCodec.H264AnnexB)
        {
            // A reset can reopen a different backend. Wait only when we have
            // retained headers and leave validation to the selected decoder.
            var unit = avc.Observe(data);
            if (resumeAvc)
            {
                if (!unit.HasIdr) return;
                resumeAvc = false;
                if (avc.HasBothFor(unit)) data = avc.Restore(data, unit);
            }
        }
        // Do not let a stalled decoder retain unbounded input, even on a corrupt live stream.
        while (true)
        {
            var active = decoder ?? throw new InvalidOperationException($"{codec} decoder initialization failed.");
            try
            {
                active.Push(data, presentationTime, decodeTime);
                if (decoder == active && startup != null)
                {
                    if (startup.Count >= 16 || data.Length > 16 * 1024 * 1024 - startupBytes)
                        throw new InvalidDataException($"{codec} decoder did not produce a picture within the startup budget.");
                    startup.Add((data.ToArray(), presentationTime, decodeTime));
                    startupBytes += data.Length;
                }
                return;
            }
            catch (Exception error) when (CanRetry(active, error))
            {
                if (!ReplaceAndReplay(error)) return;
            }
        }
    }

    public void Drain() => Drain(default);
    public void Drain(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (drained) return;
        cancellationToken.ThrowIfCancellationRequested();
        drained = true;
        while (decoder is { } active)
        {
            Exception failure;
            try
            {
                active.Drain(cancellationToken);
                if (decoder != active || startup is not { Count: > 0 }) return;
                failure = new InvalidDataException($"{codec} decoder drained without a picture.");
            }
            catch (Exception error) when (CanRetry(active, error)) { failure = error; }
            if (!ReplaceAndReplay(failure, cancellationToken)) return;
        }
    }

    private void Release()
    {
        var active = decoder;
        decoder = null;
        active?.Dispose();
    }

    public void Reset()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        Release();
        startup = null;
        resumeAvc = avc.HasAny;
        next = startupBytes = 0;
        selection = new(codec, selection.Hlg);
        drained = false;
        OpenNext();
    }

    public void Dispose()
    {
        disposed = true;
        startup = null;
        Release();
    }
}
