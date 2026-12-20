namespace HaishinKit.Codecs;

/// <summary>Convenience registration for applications that install all software providers.</summary>
public static class SoftwareCodecs
{
    public static void RegisterAll()
    {
        OpenH264Codec.Register();
        AomCodec.Register();
        De265Codec.Register();
        VpxCodec.Register();
        OpusCodec.Register();
        FdkAacCodec.Register();
    }
}
