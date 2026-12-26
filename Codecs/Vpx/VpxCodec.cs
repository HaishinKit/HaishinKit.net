using HaishinKit.Codecs.Vpx;
using HaishinKit.Streaming;

namespace HaishinKit.Codecs;

/// <summary>Registers VP8 and VP9 for all registries, without opening the native bridge.</summary>
public static class VpxCodec
{
    public static void Register()
    {
        var encoder = new VpxVideoEncoderFactory();
        var decoder = new VpxVideoDecoderFactory();
        SoftwareVideoCodecs.Register([VideoStreamCodec.Vp8, VideoStreamCodec.Vp9], encoder, decoder, probe: CanDecode);
    }

    private static bool CanDecode() => NativeBridgeProbe.Inspect(NativeLibraryNames.Vpx,
        typeof(VpxCodec).Assembly, static bridge => bridge.HasExports("hkvpx_decoder_next_frame"));
}
