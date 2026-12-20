using HaishinKit.Streaming;

namespace HaishinKit.Codecs;

/// <summary>Encodes limited-range BT.2020 HLG P010 as HEVC Main10 Annex B with 10-bit x265.</summary>
/// <remarks>Use a dedicated HLG registry. The default HEVC encoder accepts NV12.</remarks>
public sealed class LinuxHevcHlgEncoderFactory : IVideoEncoderFactory
{
    public string Identifier => "linux-hevc-hlg";
    public IReadOnlyCollection<VideoStreamCodec> Codecs => [VideoStreamCodec.HevcAnnexB];

    // Route an HLG request here even if the bridge is missing. Never fall back to SDR.
    public bool IsAvailable(VideoStreamCodec codec, VideoEncoderSettings settings) =>
        OperatingSystem.IsLinux() && settings.MaxBFrames == 0 && codec == VideoStreamCodec.HevcAnnexB;

    public IVideoEncoder Create(VideoStreamCodec codec, VideoEncoderSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.MaxBFrames != 0) throw new NotSupportedException("HLG does not support a B-frame override.");
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Linux HEVC HLG requires Linux.");
        if (codec != VideoStreamCodec.HevcAnnexB) throw new NotSupportedException("Expected HEVC Main10.");
        return new LinuxVideo.Encoder(codec, settings, hlg: true);
    }
}
