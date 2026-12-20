using HaishinKit.Streaming;

namespace HaishinKit.Codecs.Vpx;

internal sealed class VpxVideoDecoderFactory : IVideoDecoderFactory
{
    public string Identifier => "libvpx";
    public IReadOnlyCollection<VideoStreamCodec> Codecs => [VideoStreamCodec.Vp8, VideoStreamCodec.Vp9];

    public bool IsAvailable(VideoStreamCodec codec) =>
        (OperatingSystem.IsLinux() || OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()) && codec is VideoStreamCodec.Vp8 or VideoStreamCodec.Vp9;

    public IVideoDecoder Create(VideoStreamCodec codec, VideoDecoderOutput output) =>
        new VpxPlaybackDecoder(output, codec == VideoStreamCodec.Vp8);
}
