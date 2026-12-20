using HaishinKit.Mixer.Graphics;
using HaishinKit.Streaming;

namespace HaishinKit.Codecs.VideoToolbox;

/// <summary>Encodes limited-range BT.2020 HLG P010 frames as HEVC Main10 Annex B on macOS.</summary>
/// <remarks>Register on a dedicated P010 output registry only. The default VideoToolbox factory takes NV12.</remarks>
public sealed class VideoToolboxHlgEncoderFactory : IVideoEncoderFactory
{
    readonly bool requireHardware;

    public VideoToolboxHlgEncoderFactory() { }
    internal VideoToolboxHlgEncoderFactory(bool requireHardware) => this.requireHardware = requireHardware;

    public string Identifier => requireHardware ? "video-toolbox-hevc-hlg-hardware" : "video-toolbox-hevc-hlg";
    public IReadOnlyCollection<VideoStreamCodec> Codecs => [VideoStreamCodec.HevcAnnexB];

    // Route an explicit HLG request to Create even if the native bridge is missing.
    // Falling through to the SDR encoder would reinterpret the input format.
    public bool IsAvailable(VideoStreamCodec codec, VideoEncoderSettings settings) =>
        OperatingSystem.IsMacOS() && settings.MaxBFrames == 0 && codec == VideoStreamCodec.HevcAnnexB;

    public IVideoEncoder Create(VideoStreamCodec codec, VideoEncoderSettings settings)
    {
        if (settings.MaxBFrames != 0) throw new NotSupportedException("HLG does not support a B-frame override.");
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("VideoToolbox requires macOS.");
        return VideoToolboxEncoderFactory.CreateEncoder(codec, settings, hlg: true, hardware: requireHardware);
    }

    /// <summary>Tests a complete encode of one black P010 picture. Run on a worker thread.</summary>
    public static bool CanEncode(VideoEncoderSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return HlgVideoOutput.ProbeEncoder(VideoStreamCodec.HevcAnnexB, settings).Available;
    }
}
