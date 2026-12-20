#if !WINDOWS
using HaishinKit.Streaming;

namespace HaishinKit.Codecs.Linux;

/// <summary>Encodes limited-range BT.2020 HLG P010 as HEVC Main10 Annex B on Linux.</summary>
/// <remarks>Use a dedicated HLG registry. The GPU and driver are checked at creation, with no software fallback.</remarks>
public sealed class LinuxHardwareHlgEncoderFactory(string hardware) : IVideoEncoderFactory
{
    private readonly string backend = hardware is "nvenc" or "vaapi" ? hardware :
        throw new ArgumentException("Expected nvenc or vaapi.", nameof(hardware));

    public string Identifier => $"{backend}-hevc-hlg";
    public IReadOnlyCollection<VideoStreamCodec> Codecs => [VideoStreamCodec.HevcAnnexB];

    // Claim the route before opening the driver so rejected settings cannot select an SDR encoder.
    public bool IsAvailable(VideoStreamCodec codec, VideoEncoderSettings settings) =>
        OperatingSystem.IsLinux() && codec == VideoStreamCodec.HevcAnnexB;

    public IVideoEncoder Create(VideoStreamCodec codec, VideoEncoderSettings settings)
    {
        if (!IsAvailable(codec, settings)) throw new NotSupportedException("Expected Linux HEVC HLG.");
        return new HardwareHlgEncoderFactory(backend, codec).Create(codec, settings);
    }
}
#endif
