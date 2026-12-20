using HaishinKit.Streaming;

namespace HaishinKit.Codecs.Aom;

internal sealed class AomVideoEncoderFactory : IVideoEncoderFactory
{
    public string Identifier => "libaom";
    public IReadOnlyCollection<VideoStreamCodec> Codecs => [VideoStreamCodec.Av1];

    public bool IsAvailable(VideoStreamCodec codec, VideoEncoderSettings settings) =>
        OperatingSystem.IsWindows() && codec == VideoStreamCodec.Av1;

    public IVideoEncoder Create(VideoStreamCodec codec, VideoEncoderSettings settings) =>
        new Av1MixerVideoEncoder(settings.Width, settings.Height, settings.FrameRate, settings.Bitrate, settings.GopSize);
}
