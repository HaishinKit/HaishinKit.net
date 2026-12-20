using HaishinKit.Streaming;

namespace RtmpMonitor;

// Keep the desktop sample's labels, ordering and command mapping together.
internal static class CodecChoices
{
    private static readonly (string Name, VideoStreamCodec Codec)[] videos =
    [
        ("H.264", VideoStreamCodec.H264AnnexB), ("HEVC", VideoStreamCodec.HevcAnnexB),
        ("AV1", VideoStreamCodec.Av1), ("VP8", VideoStreamCodec.Vp8), ("VP9", VideoStreamCodec.Vp9)
    ];
    private static readonly (string Name, AudioStreamCodec Codec)[] audio =
        [("Opus", AudioStreamCodec.Opus), ("AAC-LC", AudioStreamCodec.AacRaw)];

    internal static string Name(VideoStreamCodec codec) =>
        videos.FirstOrDefault(option => option.Codec == codec).Name ?? codec.ToString().ToUpperInvariant();
    internal static string Name(AudioStreamCodec codec) =>
        audio.FirstOrDefault(option => option.Codec == codec).Name ?? codec.ToString();

    internal static string[] VideoNames => videos.Select(option => option.Name).ToArray();
    internal static string[] AudioNames => audio.Select(option => option.Name).ToArray();
    internal static int DefaultAudioIndex => OperatingSystem.IsLinux() ? 0 : 1;

    internal static bool TryGet(int videoIndex, int audioIndex, out VideoStreamCodec video, out AudioStreamCodec sound)
    {
        video = default; sound = default;
        if ((uint)videoIndex >= (uint)videos.Length || (uint)audioIndex >= (uint)audio.Length) return false;
        video = videos[videoIndex].Codec; sound = audio[audioIndex].Codec;
        return true;
    }
}
