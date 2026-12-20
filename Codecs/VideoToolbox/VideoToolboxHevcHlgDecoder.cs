using HaishinKit.Codecs.VideoToolbox;
using HaishinKit.Mixer.Video;
using HaishinKit.Streaming;

namespace HaishinKit.Codecs;

/// <summary>Opt-in macOS VideoToolbox decoder for limited-range BT.2020 HLG HEVC Main10 in P010.</summary>
public sealed class VideoToolboxHevcHlgDecoder : IVideoDecoderFactory
{
    public static readonly VideoToolboxHevcHlgDecoder Instance = new();
    private static readonly object HostGate = new();
    private static bool hostVerified;

    // A temporary session failure must not disable HEVC for the whole process.
    private static bool HostAvailable()
    {
        lock (HostGate)
        {
            if (!hostVerified)
                hostVerified = CodecCapabilities.Probe(() => Verify(requireHardware: false)).Available;
            return hostVerified;
        }
    }

    private readonly bool requireHardware;

    public VideoToolboxHevcHlgDecoder() { }
    internal VideoToolboxHevcHlgDecoder(bool requireHardware) => this.requireHardware = requireHardware;

    public string Identifier => requireHardware ? "video-toolbox-hevc-hlg-hardware" : "video-toolbox-hevc-hlg";
    public IReadOnlyCollection<VideoStreamCodec> Codecs => [VideoStreamCodec.HevcAnnexB];

    /// <summary>Checks a small Main10 frame until the first successful host decode. A hardware-only request
    /// repeats this check on reconnect to recover from transient device failures.</summary>
    public bool IsAvailable(VideoStreamCodec codec) =>
        codec == VideoStreamCodec.HevcAnnexB && OperatingSystem.IsMacOS() &&
        (requireHardware ? CodecCapabilities.Probe(() => Verify(requireHardware: true)).Available : HostAvailable());

    internal static void Verify(bool requireHardware)
    {
        // An HEVC-capable machine may have only the SDR bridge or lack P010 output.
        // Use the 96x64 x265 Main10 color fixture from validation/linux-hevc-hlg.
        bool decoded = false;
        using var decoder = VideoToolboxDecoderFactory.CreateHlg((frame, _, _) =>
            decoded = frame.Format == VideoLayerFormat.P010HlgBt2020 && frame.Width == 96 && frame.Height == 64, requireHardware);
        decoder.Push(Convert.FromBase64String(
            "AAAAAUABDAH//wIgAAADAJAAAAMAAAMAHroCQAAAAAFCAQECIAAAAwCQAAADAAADAB6gMIEE2W6Skwua" +
            "hIkEggAAAwACAAADADwQAAAAAUQBwHGBEgAAAAEoAawa4O/eM/7llf//3L75D8pJUC82CjyE6YPg"),
            TimeSpan.Zero);
        decoder.Drain();
        if (!decoded) throw new NotSupportedException("VideoToolbox could not decode the Main10 HLG test frame.");
    }

    // Explicit hardware sessions probe on connection. Open the actual decoder without
    // repeating the fixture decode when the first live packet arrives.
    public IVideoDecoder Create(VideoStreamCodec codec, VideoDecoderOutput output) =>
        codec == VideoStreamCodec.HevcAnnexB && OperatingSystem.IsMacOS() && (requireHardware || HostAvailable())
            ? VideoToolboxDecoderFactory.CreateHlg(output, requireHardware)
            : throw new NotSupportedException("VideoToolbox HEVC HLG decoding is unavailable.");
}
