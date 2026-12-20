using HaishinKit.Streaming;

namespace HaishinKit.Mixer.Recording;

/// <summary>Container limits before loading any encoder or file writer.</summary>
/// <remarks>Each Tracks entry is a complete selection. Only enabled tracks need matching codecs.</remarks>
public sealed record MediaRecordingOptions(
    IReadOnlyList<MediaRecordingTracks> Tracks,
    IReadOnlyList<VideoStreamCodec> VideoCodecs,
    IReadOnlyList<AudioStreamCodec> AudioCodecs,
    bool OwnsEncoders = false);

/// <summary>Recording routes compiled for the current platform. Native libraries may still be missing.</summary>
public static class MediaRecordingCapabilities
{
    static readonly MediaRecordingOptions transport = new(
        [MediaRecordingTracks.AudioVideo],
        [VideoStreamCodec.H264AnnexB, VideoStreamCodec.HevcAnnexB],
        [AudioStreamCodec.AacRaw, AudioStreamCodec.Opus]);
    static readonly MediaRecordingOptions mp4 = new(
        [MediaRecordingTracks.AudioVideo, MediaRecordingTracks.Video, MediaRecordingTracks.Audio],
        [VideoStreamCodec.H264AnnexB], [AudioStreamCodec.AacRaw]);
    static readonly MediaRecordingOptions videoMp4 = mp4 with
    {
        Tracks = [MediaRecordingTracks.AudioVideo, MediaRecordingTracks.Video]
    };

    /// <summary>Returns null for an unknown container or unavailable OS route.
    /// See QueuedMediaRecording.SupportsSettings for PCM, geometry and encoding limits.</summary>
    public static MediaRecordingOptions? GetOptions(MediaRecordingContainer container) => container switch
    {
        MediaRecordingContainer.MpegTransportStream => transport,
        MediaRecordingContainer.Mp4 => mp4,
        MediaRecordingContainer.FragmentedMp4 => videoMp4,
#if WINDOWS
        MediaRecordingContainer.NativeMp4 when OperatingSystem.IsWindows() => mp4,
#else
        MediaRecordingContainer.NativeMp4 when OperatingSystem.IsMacOSVersionAtLeast(27, 2) =>
            videoMp4 with { OwnsEncoders = true },
#endif
        _ => null
    };
}
