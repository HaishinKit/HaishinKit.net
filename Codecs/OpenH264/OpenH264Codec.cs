using HaishinKit.Codecs.OpenH264;
using HaishinKit.Streaming;

namespace HaishinKit.Codecs;

/// <summary>Registers the Linux OpenH264 bridge for all registries.</summary>
public static class OpenH264Codec
{
    public static void Register()
    {
        if (OperatingSystem.IsLinux())
            SoftwareVideoCodecs.Register([VideoStreamCodec.H264AnnexB],
                new OpenH264VideoEncoderFactory(), new OpenH264VideoDecoderFactory(), probe: OpenH264Decoder.IsAvailable);
    }
}
