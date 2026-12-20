using HaishinKit.Mixer.Graphics;
using HaishinKit.Mixer.Screens;
using HaishinKit.Streaming;

namespace HaishinKit.Codecs;

public sealed partial class VideoCodecRegistry
{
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

    // Try actual session creation once per candidate. Probing separately would open each device twice.
    private IVideoDecoderFactory[] SdrCandidates(VideoStreamCodec codec)
    {
        int? budget = SdrBudget(codec);
#if WINDOWS
        if (!OperatingSystem.IsWindows()) return [];
        var device = codec == VideoStreamCodec.Av1 ? Av1PlaybackDevice ?? SdrPlaybackDevice : SdrPlaybackDevice;
        // A single byte forces eviction to host memory when the next picture arrives.
        var native = device != null
            ? new GpuPlaybackDecoderFactory(codec, device) { MaximumRetainedBytes = budget ?? 1, RequireHardware = true }
            : new GpuPlaybackDecoderFactory(codec) { MaximumRetainedBytes = budget ?? 1, RequireHardware = true };
        var nvdec = new NvdecVideoDecoderFactory
        {
            Device = device, MaximumRetainedBytes = device == null ? 0 : budget ?? 0
        };
#else
        if (OperatingSystem.IsMacOS() && codec != VideoStreamCodec.Av1)
            return budget is int limit && AppleVideoFrame.IsSupported
                ? [new GpuPlaybackDecoderFactory(codec) { MaximumRetainedBytes = limit, RequireHardware = true }]
                : [new VideoToolbox.VideoToolboxDecoderFactory(requireHardware: true)];
        if (!OperatingSystem.IsLinux()) return [];
        IVideoDecoderFactory native = budget is int bytes
            ? new GpuPlaybackDecoderFactory(codec) { MaximumRetainedBytes = bytes }
            : new Linux.VaapiVideoDecoderFactory();
        var nvdec = new NvdecVideoDecoderFactory { MaximumRetainedBytes = budget ?? 0 };
#endif
        return codec == VideoStreamCodec.Av1
            ? [native, nvdec, new VulkanVideo.VulkanAv1DecoderFactory { MaximumRetainedBytes = budget }]
            : [native, nvdec];
    }

    // FourCC negotiation only needs a hardware probe when the standard decoder is missing.
    internal bool HasAutomaticAv1Hardware() => HasAutomaticHardware(VideoStreamCodec.Av1);
    internal bool HasAutomaticAvcHardware() => HasAutomaticHardware(VideoStreamCodec.H264AnnexB);
    internal bool HasAutomaticHevcHardware() => HasAutomaticHardware(VideoStreamCodec.HevcAnnexB);

    private bool HasAutomaticHardware(VideoStreamCodec codec)
    {
        foreach (var candidate in SdrCandidates(codec))
        {
            try
            {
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
    private readonly IVideoDecoderFactory[] hardware;
    private readonly Func<VideoDecoderOutput, IVideoDecoder> software;
    private readonly VideoDecoderOutput output;
    private IVideoDecoder? decoder;
    private int next, startupBytes;
    private List<(byte[] Data, TimeSpan Pts, TimeSpan? Dts)>? startup;
    private bool drained, disposed;
    private byte[] sps = [], pps = [];
    private bool resumeAvc;

    // An SRT discontinuity can reopen a different backend. Preserve the Annex B
    // configuration even when the sender only sent it at the start of the stream.
    private ReadOnlySpan<byte> PrepareAvc(ReadOnlySpan<byte> data)
    {
        bool hasSps = false, hasPps = false;
        int start = AnnexB.FindStartCode(data, 0, out int prefix);
        while (start + prefix < data.Length)
        {
            int nal = start + prefix;
            int type = data[nal] & 31;
            if (type is >= 1 and <= 5)
            {
                if (!resumeAvc) return data;
                if (type != 5) return default;
                resumeAvc = false;
                if ((!hasSps || !hasPps) && sps.Length != 0 && pps.Length != 0)
                    return (byte[])[.. sps, .. pps, .. data];
                return data;
            }
            int next = AnnexB.FindStartCode(data, nal + 1, out int nextPrefix);
            if (type is 7 or 8)
            {
                ref var cached = ref (type == 7 ? ref sps : ref pps);
                var parameter = data[start..next];
                if (!parameter.SequenceEqual(cached))
                    cached = parameter.Length <= 65536 ? parameter.ToArray() : [];
                hasSps |= type == 7;
                hasPps |= type == 8;
            }
            start = next;
            prefix = nextPrefix;
        }
        return resumeAvc ? default : data;
    }

    internal AutomaticVideoDecoder(VideoStreamCodec codec, IVideoDecoderFactory[] hardware,
        Func<VideoDecoderOutput, IVideoDecoder> software, VideoDecoderOutput output)
    {
        this.codec = codec;
        this.hardware = hardware;
        this.software = software;
        this.output = output;
        OpenNext();
    }

    internal string? Provider { get; private set; }
    internal static bool Unavailable(Exception error) =>
        GpuVideoCapabilities.Recoverable(error) || error is InvalidDataException;

    private void Deliver(ScreenFrame frame, TimeSpan pts, TimeSpan duration)
    {
        startup = null;
        output(frame, pts, duration);
    }

    private void OpenNext()
    {
        while (next < hardware.Length)
        {
            var candidate = hardware[next++];
            try
            {
                decoder = candidate.Create(codec, Deliver);
                Provider = candidate switch
                {
                    CodecCapabilities.HlgSelection selection => selection.Provider,
                    NvdecVideoDecoderFactory => "NVDEC",
                    VulkanVideo.VulkanAv1DecoderFactory => "Vulkan Video",
                    _ when OperatingSystem.IsMacOS() => "VideoToolbox",
                    _ => OperatingSystem.IsWindows() ? "Media Foundation" : "VA-API"
                };
                startup ??= [];
                return;
            }
            catch (Exception error) when (Unavailable(error)) { }
        }
        startup = null;
        Provider = null;
        // Pass through the original callback so playback can rent and return host buffers.
        decoder = software(output);
    }

    private bool ReplaceAndReplay(CancellationToken cancellation = default)
    {
        var prefix = startup!;
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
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
            catch (Exception error) when (CanRetry(active, error)) { }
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
            data = PrepareAvc(data);
            if (data.IsEmpty) return;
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
                if (!ReplaceAndReplay()) return;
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
            try
            {
                active.Drain(cancellationToken);
                if (decoder != active || startup is not { Count: > 0 }) return;
            }
            catch (Exception error) when (CanRetry(active, error)) { }
            if (!ReplaceAndReplay(cancellationToken)) return;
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
        resumeAvc = sps.Length != 0 || pps.Length != 0;
        next = startupBytes = 0;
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
