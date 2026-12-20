using HaishinKit.Codecs;
using HaishinKit.Mixer;
using HaishinKit.Mixer.Audio;
using HaishinKit.Streaming.Srt;

namespace HaishinKit.Streaming;

/// <summary>Opt-in Kotlin-style defaults for playback, AAC publication and diagnostic history.</summary>
public static class KotlinCompatibilityProfile
{
    /// <summary>Kotlin AAC-LC settings for <see cref="AudioCodec.CreateEncoder"/> with <see cref="AudioStreamCodec.AacRaw"/>.</summary>
    /// <remarks>Use matching 44.1 kHz mono PCM. If Media Foundation rejects 64 kbps, explicitly select
    /// 96 kbps with <c>AacEncoderSettings with { Bitrate = 96_000 }</c>.</remarks>
    public static AudioEncoderSettings AacEncoderSettings { get; } = new(44_100, 1, 64_000);

    /// <summary>PCM format to use with <see cref="AacEncoding"/> for publication or recording.</summary>
    public static MixerAudioFormat AacMixerFormat { get; } = new(AacEncoderSettings.SampleRate, AacEncoderSettings.Channels);

    /// <summary>Kotlin video and AAC-LC encoding settings for a mixer configured with <see cref="AacMixerFormat"/>.</summary>
    public static MediaMixerEncoding AacEncoding => MediaMixerEncoding.KotlinAacLcDefaults;

    public static StreamSession CreatePlaybackSession(string destination, string? whepBearerToken = null,
        VideoStreamCodec whepVideoCodec = VideoStreamCodec.H264AnnexB, IReadOnlyList<string>? iceServers = null,
        SrtCallerOptions? srtOptions = null, bool rtmpHlgPlayback = false,
        VideoCodecRegistry? videoCodecs = null, bool useVulkanAv1Decoder = false) =>
        StreamSessionFactory.CreateManagedPlaybackSession(destination, whepBearerToken, whepVideoCodec, iceServers,
            srtOptions, rtmpHlgPlayback, videoCodecs, useVulkanAv1Decoder);

    /// <summary>Creates a bounded statistics archive in a dedicated directory. Lifecycle events may exceed
    /// the per-recording statistics limit. Completing a recording can prune older completed recordings.</summary>
    public static StreamSessionArchive CreateDiagnosticArchive(string directory) =>
        new(directory, new StreamSessionArchiveRetention { PreserveLifecycleEventsAfterLimit = true });
}
