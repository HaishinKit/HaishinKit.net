using HaishinKit.Mixer.Audio;
using HaishinKit.Mixer.Video;
using HaishinKit.Streaming;

namespace HaishinKit.Mixer;

/// <summary>Video and audio settings for a portable mixer publication.</summary>
/// <remarks>Video geometry and PCM format come from the mixer. An unconfigured mixer uses 48 kHz stereo.</remarks>
public sealed record MediaMixerEncoding(int FrameRate = 30, int VideoBitrate = 1_800_000,
    int AudioBitrate = 128_000, AudioStreamCodec AudioCodec = AudioStreamCodec.Opus)
{
    public IReadOnlyList<VideoInputEncoding> VideoInputs { get; init; } = [];
    public IReadOnlyList<AudioMixTrack> AudioMixTracks { get; init; } = [];
    public AdditionalTrackFailurePolicy TrackFailurePolicy { get; init; }

    /// <summary>Additional SDR encodings of the same program, in decreasing resolution order.</summary>
    public IReadOnlyList<VideoRendition> VideoRenditions { get; init; } = [];

    /// <summary>Additional mono soundtracks derived from individual mixer PCM channels.</summary>
    public IReadOnlyList<AudioChannelTrack> AudioChannelTracks { get; init; } = [];

    /// <summary>Encoded video format. VP8, VP9 and AV1 require a compatible transport such as Enhanced RTMP. AV1 encoders supply in-band sequence headers.</summary>
    public VideoStreamCodec VideoCodec { get; init; } = VideoStreamCodec.H264AnnexB;

    /// <summary>Optional H.264 profile IDC (66 Baseline, 77 Main or 100 High). Null keeps the encoder default.</summary>
    public int? H264Profile { get; init; }

    /// <summary>Optional AVC level IDC, for example 32 for level 3.2. Backend support varies.</summary>
    public uint? H264Level { get; init; }

    /// <summary>Try compatible hardware before the platform default at publication startup.
    /// Explicit factories, registered overrides and recordings keep their own selection.
    /// Set false to use the previous platform default.</summary>
    public bool PreferHardware { get; init; } = true;

    /// <summary>Explicit encoder factory. Leave null for registry selection.</summary>
    public string? VideoEncoderIdentifier { get; init; }

    /// <summary>Maximum consecutive B-frames for RTMP or SRT publishing. Nonzero values
    /// require an explicit VideoEncoderIdentifier from CodecCapabilities.GetBFrameEncoder
    /// or the registered MediaFoundationDxgiEncoderFactory identifier.</summary>
    /// <remarks>With B-frames, RTMP and SRT need continuous audio and video on the same
    /// timeline to establish decode times. Mix silent PCM when no audio source is active.
    /// Without audio the publisher cannot release buffered pictures.</remarks>
    public int MaxBFrames { get; init; }

    /// <summary>Maximum distance between keyframes in frames. Null uses the encoder default.</summary>
    public uint? GopSize { get; init; }

    /// <summary>Use fresh WHIP receiver estimates up to VideoBitrate on encoders supporting runtime changes.</summary>
    public bool AdaptVideoBitrate { get; init; }

    /// <summary>Kotlin-style H.264 Baseline at 30 fps with a two-second GOP and AAC-LC at 96 kbps.</summary>
    /// <remarks>Requests AVC level 3.2 on each desktop backend.</remarks>
    public static MediaMixerEncoding KotlinDefaults { get; } = new(30, 640_000, 96_000, AudioStreamCodec.AacRaw)
    {
        H264Profile = 66,
        H264Level = 32,
        GopSize = 60
    };

    /// <summary>Kotlin video settings with 64 kbps AAC-LC. Use a mixer configured for 44.1 kHz mono.</summary>
    /// <remarks>Pass <see cref="KotlinCompatibilityProfile.AacMixerFormat"/> to <see cref="CreateKotlinDefaultMixer"/>.</remarks>
    public static MediaMixerEncoding KotlinAacLcDefaults { get; } = KotlinDefaults with
    {
        AudioBitrate = KotlinCompatibilityProfile.AacEncoderSettings.Bitrate
    };

    /// <summary>Creates an 854 by 480 mixer with 48 kHz stereo PCM or the supplied audio format.</summary>
    public static MediaMixer CreateKotlinDefaultMixer(IVideoCompositor? compositor = null, MixerAudioFormat? audioFormat = null) =>
        new(854, 480, compositor, audioFormat ?? new MixerAudioFormat(48_000, 2));
}
