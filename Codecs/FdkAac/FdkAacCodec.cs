using HaishinKit.Codecs.FdkAac;

namespace HaishinKit.Codecs;

/// <summary>Optional software AAC-LC encoder and playback decoder backed by FDK-AAC 2.x.</summary>
public static class FdkAacCodec
{
    /// <summary>Enable FDK-AAC for all audio registries. Safe to call more than once.</summary>
    public static void Register() => AudioCodecRegistry.Install(new FdkAacEncoderFactory());
}
