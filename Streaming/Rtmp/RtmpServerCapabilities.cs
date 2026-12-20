using HaishinKit.Mixer;

namespace HaishinKit.Streaming.Rtmp;

/// <summary>Server capabilities reported by the successful RTMP connect response.</summary>
/// <remarks>Codec support is interpreted in the direction of publishing to the server.
/// The local encoder, application policy and stream format can further limit publication.</remarks>
public sealed class RtmpServerCapabilities
{
    private const uint CanDecode = 0x01, CanForward = 0x04;
    private const uint ModEx = 0x04, TimestampNanoOffset = 0x08;
    private static readonly VideoStreamCodec[] VideoPreference =
        [VideoStreamCodec.HevcAnnexB, VideoStreamCodec.Av1, VideoStreamCodec.Vp9, VideoStreamCodec.Vp8, VideoStreamCodec.H264AnnexB];
    private readonly VideoStreamCodec[] video;
    private readonly AudioStreamCodec[] audio;
    private readonly HashSet<string> enhanced = new(StringComparer.Ordinal);

    internal RtmpServerCapabilities(IReadOnlyDictionary<string, object?>? info,
        IReadOnlyDictionary<string, object?>? properties = null)
    {
        // Servers can put capabilities in Properties, Information, or both. Keep the
        // status event's original Information object and prefer its values when repeated.
        object? Field(string key) => info != null && info.TryGetValue(key, out var value)
            ? value : properties?.GetValueOrDefault(key);
        uint flags = Mask(Field("capsEx"));
        SupportsMultitrack = (flags & RtmpMultitrack.Capability) != 0;
        SupportsModEx = (flags & ModEx) != 0;
        SupportsNanosecondTimestamps = SupportsModEx && (flags & TimestampNanoOffset) != 0;
        SupportsVideoMetadata = (Mask(Field("videoFunction")) & (0x02 | 0x04)) != 0;

        // Take a snapshot before delivering the status event. Its nested AMF values may be mutable.
        var list = Field("fourCcList") as IReadOnlyList<object?>;
        var videoMap = Field("videoFourCcInfoMap") as IReadOnlyDictionary<string, object?>;
        var audioMap = Field("audioFourCcInfoMap") as IReadOnlyDictionary<string, object?>;
        bool avc = Field("videoCodecs") is not { } videoMask || (Mask(videoMask) & 0x80) != 0;
        bool aac = Field("audioCodecs") is not { } audioMask || (Mask(audioMask) & 0x400) != 0;

        // Map flags describe a direction. Only fall back to the older, directionless
        // list for a track without a map. H.264 and AAC can use legacy RTMP headers.
        bool Accepts(IReadOnlyDictionary<string, object?>? map, string fourCc, bool legacy = false)
        {
            if (map != null)
            {
                bool any = map.TryGetValue("*", out var wildcard);
                bool specific = map.TryGetValue(fourCc, out var value);
                if (!any && !specific) return legacy;
                if (((Mask(wildcard) | Mask(value)) & (CanDecode | CanForward)) == 0) return false;
            }
            else if (list is null || !(list.Contains(fourCc) || list.Contains("*")))
                return legacy;
            enhanced.Add(fourCc);
            return true;
        }

        video = VideoPreference.Where(codec =>
            Accepts(videoMap, RtmpVideoMetadata.FourCc(codec), avc && codec == VideoStreamCodec.H264AnnexB)).ToArray();
        var audios = new List<AudioStreamCodec>();
        if (Accepts(audioMap, "Opus")) audios.Add(AudioStreamCodec.Opus);
        if (Accepts(audioMap, "mp4a", aac)) audios.Add(AudioStreamCodec.AacRaw);
        audio = audios.ToArray();
        // The codec header is independent of ModEx. Preserve the legacy framing when
        // both forms are allowed and the peer does not request timestamp extensions.
        UseEnhancedAvc = enhanced.Contains("avc1") && (!avc || SupportsNanosecondTimestamps);
        UseEnhancedAac = enhanced.Contains("mp4a") && (!aac || SupportsNanosecondTimestamps);
    }

    /// <summary>Whether the server advertises Enhanced RTMP v2 multitrack messages.</summary>
    public bool SupportsMultitrack { get; }

    internal void RequireMultitrack(StreamPublishFormat format)
    {
        if (!format.IsMultitrack) return;
        if (!SupportsMultitrack)
            throw new NotSupportedException("The RTMP server did not advertise Enhanced RTMP v2 multitrack support.");
        // A legacy AVC or AAC bit cannot authorize the FourCC header required by OneTrack.
        if (!RtmpMultitrack.Codecs(format).All(enhanced.Contains))
            throw new NotSupportedException("The RTMP server does not accept all requested multitrack codecs.");
    }

    // AMF0 numbers are doubles. Never round a malformed value into a supported capability.
    private static uint Mask(object? value) =>
        value is double number && number is >= 0 and <= uint.MaxValue && number == Math.Truncate(number)
            ? (uint)number : 0;

    /// <summary>Whether the server reports that it can parse ModEx packet modifiers.</summary>
    public bool SupportsModEx { get; }

    /// <summary>Whether the server advertises both ModEx and nanosecond timestamp offsets.</summary>
    public bool SupportsNanosecondTimestamps { get; }

    /// <summary>Whether the server advertises video metadata frames or HDR support, which implies colorInfo support.</summary>
    public bool SupportsVideoMetadata { get; }

    internal bool UseEnhancedAvc { get; }
    internal bool UseEnhancedAac { get; }

    /// <summary>Whether the server can decode or forward this video codec. Assumes H.264 unless denied.</summary>
    /// <param name="codec">The video codec to publish.</param>
    /// <returns>True for an accepted codec, including the legacy fallback.</returns>
    public bool CanReceive(VideoStreamCodec codec) => video.Contains(codec);

    /// <summary>Whether the server can decode or forward this audio codec. Assumes AAC unless denied.</summary>
    /// <param name="codec">The audio codec to publish.</param>
    /// <returns>True for an accepted codec, including the legacy fallback.</returns>
    public bool CanReceive(AudioStreamCodec codec) => audio.Contains(codec);

    internal IEnumerable<MediaMixerEncoding> GetPublicationCandidates(MediaMixerEncoding settings,
        int sampleRate, bool selectVideo, bool selectAudio)
    {
        VideoStreamCodec[] videos = selectVideo ? video : [settings.VideoCodec];
        AudioStreamCodec[] audios = selectAudio ? audio : [settings.AudioCodec];
        foreach (var picture in videos)
        {
            if (selectVideo && picture != VideoStreamCodec.H264AnnexB &&
                (settings.H264Profile != null || settings.H264Level != null ||
                 settings.MaxBFrames != 0 && picture != VideoStreamCodec.HevcAnnexB))
                continue;
            foreach (var sound in audios)
            {
                if (selectAudio && sound == AudioStreamCodec.Opus && sampleRate != 48_000)
                    continue;
                yield return settings with { VideoCodec = picture, AudioCodec = sound };
            }
        }
    }
}
