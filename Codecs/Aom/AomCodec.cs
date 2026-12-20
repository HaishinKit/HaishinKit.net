using HaishinKit.Codecs.Aom;
using HaishinKit.Streaming;

namespace HaishinKit.Codecs;

/// <summary>Optional libaom software encoding and playback for AV1 SDR and HLG.</summary>
public static class AomCodec
{
    /// <summary>Enable the software routes for all registries. Safe to call more than once.</summary>
    public static void Register() =>
        SoftwareVideoCodecs.Register([VideoStreamCodec.Av1],
#if WINDOWS
            new AomVideoEncoderFactory(), new AomSdrDecoderFactory(), probe: AomSdrDecoderFactory.CanAdvertiseSdr,
#else
            Aom.LinuxVideo.Instance, Aom.LinuxVideo.Instance,
#endif
            hlgDecoder: new AomHlgDecoder(), hlgEncoder: new AomHlgEncoderFactory());
}
