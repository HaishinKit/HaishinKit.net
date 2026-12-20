using HaishinKit.Streaming;

namespace HaishinKit.Codecs.Vpx;

internal sealed class VpxVideoEncoderFactory : IVideoEncoderFactory
{
    public string Identifier => "libvpx";
    public IReadOnlyCollection<VideoStreamCodec> Codecs => [VideoStreamCodec.Vp8, VideoStreamCodec.Vp9];

    public bool IsAvailable(VideoStreamCodec codec, VideoEncoderSettings settings) =>
        (OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) && codec is VideoStreamCodec.Vp8 or VideoStreamCodec.Vp9;

    public IVideoEncoder Create(VideoStreamCodec codec, VideoEncoderSettings settings)
    {
        if (settings.GopSize is { } frames && frames != 2UL * (uint)settings.FrameRate)
            throw new NotSupportedException("The libvpx backend uses a two-second maximum keyframe interval.");
        return new VpxMixerVideoEncoder(codec, settings.Width, settings.Height, settings.FrameRate, settings.Bitrate);
    }
}
