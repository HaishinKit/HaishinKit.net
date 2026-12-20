using HaishinKit.Streaming;

namespace HaishinKit.Codecs;

/// <summary>Optional Linux HEVC software playback using libde265.</summary>
public static class De265Codec
{
    /// <summary>Register SDR and Main10 HLG decoders on Linux. Safe to call more than once.</summary>
    public static void Register()
    {
#if !WINDOWS
        if (OperatingSystem.IsLinux())
            SoftwareVideoCodecs.Register([VideoStreamCodec.HevcAnnexB], null, LinuxVideo.Instance, LinuxHevcHlgDecoder.Instance);
#endif
    }
}
