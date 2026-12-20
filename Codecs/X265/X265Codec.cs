using HaishinKit.Streaming;

namespace HaishinKit.Codecs;

/// <summary>Optional x265 HLG encoding, plus x265 SDR and libde265 playback on Linux.</summary>
public static class X265Codec
{
    /// <summary>Enable the software routes for all registries. Safe to call more than once.</summary>
    public static void Register()
    {
#if !WINDOWS
        if (OperatingSystem.IsLinux())
        {
            SoftwareVideoCodecs.Register([VideoStreamCodec.HevcAnnexB], LinuxVideo.Instance, LinuxVideo.Instance,
                LinuxHevcHlgDecoder.Instance, new LinuxHevcHlgEncoderFactory());
            return;
        }
#endif
        SoftwareVideoCodecs.Register([VideoStreamCodec.HevcAnnexB], null, null, null, new X265HlgEncoderFactory());
    }
}
