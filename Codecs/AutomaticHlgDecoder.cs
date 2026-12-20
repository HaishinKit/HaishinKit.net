using HaishinKit.Streaming;
#if WINDOWS
using HaishinKit.Codecs.MediaFoundation;
#endif

namespace HaishinKit.Codecs;

public sealed partial class VideoCodecRegistry
{
    // Keep the explicit P010 factories and their device-specific probes in one place.
    // The order here is also used when reporting the preferred decoder.
    private CodecCapabilities.HlgSelection[] HlgCandidates(VideoStreamCodec codec)
    {
        var candidates = new List<CodecCapabilities.HlgSelection>(3);
        foreach (var (backend, format) in CodecCapabilities.HlgHardwareDecoders)
        {
            if (format != codec) continue;
            candidates.Add(CodecCapabilities.AutomaticHlgSelection(backend, codec, this));
        }
        return candidates.ToArray();
    }

    internal IVideoDecoder CreateHlgDecoder(VideoStreamCodec codec, VideoDecoderOutput output)
    {
        if (HlgFactory(codec) is { } selected) return selected.Create(codec, output);
        return new AutomaticVideoDecoder(codec, HlgCandidates(codec), host => CreateHostHlg(codec, host), output);
    }

    private static IVideoDecoder CreateHostHlg(VideoStreamCodec codec, VideoDecoderOutput output)
    {
        if (codec == VideoStreamCodec.Av1) return SoftwareVideoCodecs.Decoder(codec, hlg: true)?.Create(codec, output)
            ?? throw new NotSupportedException("AV1 HLG playback requires HaishinKit.Codecs.Aom.");
#if WINDOWS
        return new HlgP010Decoder(output);
#else
        return HostHevcHlg?.Create(codec, output) ?? throw new NotSupportedException("HEVC HLG playback requires HaishinKit.Codecs.De265 on Linux.");
#endif
    }

#if !WINDOWS
    private static IVideoDecoderFactory? HostHevcHlg => OperatingSystem.IsMacOS()
        ? VideoToolboxHevcHlgDecoder.Instance : SoftwareVideoCodecs.Decoder(VideoStreamCodec.HevcAnnexB, hlg: true);
#endif

    internal static bool HasHostHlg(VideoStreamCodec codec)
    {
        if (codec == VideoStreamCodec.Av1) return SoftwareVideoCodecs.Decoder(codec, hlg: true)?.IsAvailable(codec) == true;
#if WINDOWS
        return OperatingSystem.IsWindows() && HlgP010Decoder.IsHostSupported();
#else
        return HostHevcHlg?.IsAvailable(codec) == true;
#endif
    }

    // Negotiation only needs to know whether any route is available. Avoid opening
    // native GPU sessions twice when a host decoder already covers the format.
    internal bool HasHlgDecoder(VideoStreamCodec codec)
    {
        if (HlgFactory(codec) is { } selected) return selected.IsAvailable(codec);
        // Direct Play/Listen can run on a Windows UI thread. Media Foundation
        // initializes COM as MTA, so dispatch its probes just like session startup.
        bool sta = OperatingSystem.IsWindows() && Thread.CurrentThread.GetApartmentState() == ApartmentState.STA;
        return HasAutomaticHlgAsync(codec, sta ? CancellationToken.None : null).GetAwaiter().GetResult();
    }

    // A native probe may outlive a canceled start. Share only an unfinished
    // probe of the same format. A completed failure must not poison a reconnect.
    private sealed class HostProbe(Func<bool> check)
    {
        private readonly object gate = new();
        private Task<bool>? pending;

        internal Task<bool> Start()
        {
            lock (gate)
            {
                if (pending is not { IsCompleted: false }) pending = Task.Run(check);
                return pending;
            }
        }
    }

    private static readonly HostProbe HevcHostProbe = new(() => HasHostHlg(VideoStreamCodec.HevcAnnexB));
    private static readonly HostProbe Av1HostProbe = new(() => HasHostHlg(VideoStreamCodec.Av1));

    internal async ValueTask<bool> HasAutomaticHlgAsync(VideoStreamCodec codec, CancellationToken? startup)
    {
        startup?.ThrowIfCancellationRequested();
        var host = codec == VideoStreamCodec.Av1 ? Av1HostProbe : HevcHostProbe;
        try
        {
            if (startup is { } token
                ? await host.Start().WaitAsync(token).ConfigureAwait(false)
                : HasHostHlg(codec)) return true;
        }
        catch (Exception error) when (AutomaticVideoDecoder.Unavailable(error)) { }
        foreach (var candidate in HlgCandidates(codec))
        {
            startup?.ThrowIfCancellationRequested();
            try
            {
                if (startup is { } token
                    ? await candidate.ProbeForSession().WaitAsync(token).ConfigureAwait(false)
                    : candidate.IsAvailable(codec)) return true;
            }
            catch (Exception error) when (AutomaticVideoDecoder.Unavailable(error)) { }
        }
        return false;
    }
}
