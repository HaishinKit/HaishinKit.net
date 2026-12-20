using HaishinKit.Streaming;

namespace HaishinKit.Codecs;

/// <summary>Opt-in Linux HEVC Annex B decoder for limited-range BT.2020 HLG Main10 playback in P010.</summary>
public sealed class LinuxHevcHlgDecoder : IVideoDecoderFactory
{
    public static readonly LinuxHevcHlgDecoder Instance = new();
    public string Identifier => "linux-hevc-hlg";
    public IReadOnlyCollection<VideoStreamCodec> Codecs => [VideoStreamCodec.HevcAnnexB];

    public bool IsAvailable(VideoStreamCodec codec) =>
        OperatingSystem.IsLinux() && codec == VideoStreamCodec.HevcAnnexB && LinuxVideo.HasExport("hk_video_hevc_hlg_decoder");

    public IVideoDecoder Create(VideoStreamCodec codec, VideoDecoderOutput output) =>
        IsAvailable(codec) ? new LinuxVideo.Decoder(codec, output, hlg: true)
            : throw new NotSupportedException("Linux HEVC HLG decoding is unavailable.");
}
