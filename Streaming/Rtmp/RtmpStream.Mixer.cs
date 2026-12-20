using HaishinKit.Mixer;

namespace HaishinKit.Streaming.Rtmp;

/// <summary>Video settings used at the next mixer-backed RTMP publication.</summary>
/// <remarks>The mixer supplies the frame size. Encoder availability depends on the installed codecs.</remarks>
public sealed record VideoCodecSettings
{
    /// <summary>Additional lower-resolution video tracks derived from the same mixer output.</summary>
    public IReadOnlyList<VideoRendition> VideoRenditions { get; init; } = [];

    public IReadOnlyList<VideoInputEncoding> VideoInputs { get; init; } = [];

    private VideoStreamCodec? codec;
    internal bool HasExplicitCodec => codec.HasValue;

    /// <summary>The video codec. Defaults to H.264 unless automatic selection is enabled.</summary>
    /// <remarks>Setting this property pins the video codec even during automatic selection.</remarks>
    public VideoStreamCodec Codec { get => codec ?? VideoStreamCodec.H264AnnexB; init => codec = value; }

    /// <summary>Positive target video rate in bits per second.</summary>
    public int Bitrate { get; init; } = 1_800_000;

    /// <summary>Positive nominal frame rate in frames per second. The host drives the mixer clock.</summary>
    public int FrameRate { get; init; } = 30;

    /// <summary>Optional encoder factory identifier from the video codec registry.</summary>
    public string? EncoderIdentifier { get; init; }

    /// <summary>Maximum keyframe spacing in frames, or null for the encoder default.</summary>
    public uint? GopSize { get; init; }

    /// <summary>Maximum consecutive B-frames (0–16) for a compatible explicitly selected AVC or HEVC encoder.</summary>
    public int MaxBFrames { get; init; }

    /// <summary>Optional H.264 profile IDC. Leave null for other codecs.</summary>
    public int? H264Profile { get; init; }

    /// <summary>Optional H.264 level IDC. Leave null for other codecs.</summary>
    public uint? H264Level { get; init; }
}

/// <summary>Audio settings used at the next mixer-backed RTMP publication.</summary>
public sealed record AudioCodecSettings
{
    /// <summary>Additional mono tracks derived from selected PCM channels of the mixer.</summary>
    public IReadOnlyList<AudioChannelTrack> AudioChannelTracks { get; init; } = [];

    public IReadOnlyList<AudioMixTrack> AudioMixTracks { get; init; } = [];

    private AudioStreamCodec? codec;
    internal bool HasExplicitCodec => codec.HasValue;

    /// <summary>The audio codec. Defaults to Opus unless automatic selection is enabled.</summary>
    /// <remarks>Opus requires 48 kHz PCM and Enhanced RTMP. Setting this property pins the codec.</remarks>
    public AudioStreamCodec Codec { get => codec ?? AudioStreamCodec.Opus; init => codec = value; }

    /// <summary>Positive target audio rate in bits per second.</summary>
    public int Bitrate { get; init; } = 128_000;
}

public sealed partial class RtmpStream
{
    private MediaMixer? mixer;
    private VideoCodecSettings videoSettings = new();
    private AudioCodecSettings audioSettings = new();
    private bool automaticCodecSelection;
    private AdditionalTrackFailurePolicy trackFailurePolicy;

    public AdditionalTrackFailurePolicy TrackFailurePolicy
    {
        get { lock (gate) return trackFailurePolicy; }
        set { lock (gate) { RequireIdle(); trackFailurePolicy = value; } }
    }

    /// <summary>Opt in to selecting mixer codecs from the server capabilities and available local encoders.</summary>
    /// <remarks>Set while idle. Defaults to false. The video preference is HEVC, AV1, VP9, VP8, then H.264.
    /// Audio prefers Opus, then AAC. A server reporting no capabilities uses H.264 and AAC.
    /// An explicitly set Codec pins that track. Supply new settings without a Codec to unpin it.
    /// Selection happens before publishing. A server rejection is not retried. Pre-encoded input is unaffected.</remarks>
    public bool AutomaticCodecSelection
    {
        get { lock (gate) return automaticCodecSelection; }
        set { lock (gate) { RequireIdle(); automaticCodecSelection = value; } }
    }

    /// <summary>Actual video codec during an active mixer publication, otherwise null.</summary>
    public VideoStreamCodec? SelectedVideoCodec => SelectedEncoding?.VideoCodec;

    /// <summary>Actual audio codec during an active mixer publication, otherwise null.</summary>
    public AudioStreamCodec? SelectedAudioCodec => SelectedEncoding?.AudioCodec;

    private MediaMixerEncoding? SelectedEncoding
    {
        get { lock (gate) return state == RtmpStreamState.Publishing ? current?.MixerOutput?.SelectedEncoding : null; }
    }

    /// <summary>Video encoder settings for the next mixer publication. Replace while idle.</summary>
    public VideoCodecSettings VideoSettings
    {
        get { lock (gate) return videoSettings; }
        set { lock (gate) { RequireIdle(); videoSettings = value ?? throw new ArgumentNullException(nameof(value)); } }
    }

    /// <summary>Audio encoder settings for the next mixer publication. Replace while idle.</summary>
    public AudioCodecSettings AudioSettings
    {
        get { lock (gate) return audioSettings; }
        set { lock (gate) { RequireIdle(); audioSettings = value ?? throw new ArgumentNullException(nameof(value)); } }
    }

    internal void Attach(MediaMixer source)
    {
        lock (gate)
        {
            RequireIdle();
            if (mixer != null && mixer != source)
                throw new InvalidOperationException("Remove the RTMP stream from its previous mixer first.");
            mixer = source;
        }
    }

    internal void Detach(MediaMixer source)
    {
        lock (gate)
        {
            if (mixer != source) return;
            RequireIdle();
            mixer = null;
        }
    }

    private RtmpMixerPublication CreateMixerPublication(Route route)
    {
        if (mixer == null)
            throw new InvalidOperationException("Call mixer.AddOutput(stream) before publishing or supply an encoded format.");
        var encoding = new MediaMixerEncoding(videoSettings.FrameRate, videoSettings.Bitrate,
            audioSettings.Bitrate, audioSettings.Codec)
        {
            VideoRenditions = videoSettings.VideoRenditions.ToArray(),
            VideoInputs = videoSettings.VideoInputs.ToArray(),
            AudioMixTracks = audioSettings.AudioMixTracks.ToArray(),
            TrackFailurePolicy = trackFailurePolicy,
            AudioChannelTracks = audioSettings.AudioChannelTracks.ToArray(),
            VideoCodec = videoSettings.Codec,
            VideoEncoderIdentifier = videoSettings.EncoderIdentifier,
            GopSize = videoSettings.GopSize,
            MaxBFrames = videoSettings.MaxBFrames,
            H264Profile = videoSettings.H264Profile,
            H264Level = videoSettings.H264Level
        };
        var candidates = Connection.ServerCapabilities.GetPublicationCandidates(encoding,
            mixer.AudioFormat?.SampleRate ?? 48_000,
            automaticCodecSelection && !videoSettings.HasExplicitCodec,
            automaticCodecSelection && !audioSettings.HasExplicitCodec).ToArray();
        if (candidates.Length == 0)
            throw new NotSupportedException("The RTMP server offers no compatible codec pair for these mixer settings.");
        return new RtmpMixerPublication(mixer, candidates, route);
    }
}
