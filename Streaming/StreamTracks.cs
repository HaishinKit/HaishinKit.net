namespace HaishinKit.Streaming;

/// <summary>A separate video source, or a rendition of a declared source when SimulcastOf is specified.</summary>
public sealed record VideoTrackFormat(byte TrackId, VideoStreamFormat Format, int Bitrate = 0, byte? SimulcastOf = null);

/// <summary>A separate soundtrack. Language, if present, is a three-letter ISO 639-2 code.</summary>
public sealed record AudioTrackFormat(byte TrackId, AudioStreamFormat Format, int Bitrate = 0, string? Language = null);

/// <summary>Playback chooses one video and one audio track. Zero denotes the primary track of each kind.</summary>
public readonly record struct StreamTrackSelection(byte VideoTrackId = 0, byte AudioTrackId = 0);

public sealed partial record StreamPublishFormat
{
    public IReadOnlyList<VideoTrackFormat> AdditionalVideoTracks { get; init; } = [];
    public IReadOnlyList<AudioTrackFormat> AdditionalAudioTracks { get; init; } = [];
    public bool IsMultitrack => AdditionalVideoTracks.Count != 0 || AdditionalAudioTracks.Count != 0;

    /// <summary>Validate the track graph. Each transport also checks its codec and track constraints.</summary>
    public StreamPublishFormat ValidateTracks()
    {
        ArgumentNullException.ThrowIfNull(AdditionalVideoTracks);
        ArgumentNullException.ThrowIfNull(AdditionalAudioTracks);
        if (!IsMultitrack) return this;
        ArgumentNullException.ThrowIfNull(Video);
        ArgumentNullException.ThrowIfNull(Audio);
        if (AdditionalVideoTracks.Count > byte.MaxValue || AdditionalAudioTracks.Count > byte.MaxValue)
            throw new ArgumentException("Track IDs must fit in one byte.");
        Span<byte> kinds = stackalloc byte[256];
        kinds.Clear();
        kinds[0] = 1;
        foreach (var track in AdditionalVideoTracks)
        {
            ArgumentNullException.ThrowIfNull(track);
            if (kinds[track.TrackId] != 0)
                throw new ArgumentException("Video track IDs must be unique and nonzero.");
            if (track.Format is not { Width: > 0, Height: > 0, FrameRate: > 0, MaxBFrames: >= 0 and <= 16 } ||
                !Enum.IsDefined(track.Format.Codec) || track.Bitrate < 0)
                throw new ArgumentException("Invalid video track format or bitrate.");
            kinds[track.TrackId] = track.SimulcastOf == null ? (byte)1 : (byte)2;
        }
        foreach (var track in AdditionalVideoTracks)
            if (track.SimulcastOf is byte source && kinds[source] != 1)
                throw new ArgumentException("A rendition must reference a declared, independent video source.");
        kinds.Clear();
        kinds[0] = 1;
        foreach (var track in AdditionalAudioTracks)
        {
            ArgumentNullException.ThrowIfNull(track);
            if (kinds[track.TrackId] != 0)
                throw new ArgumentException("Audio track IDs must be unique and nonzero.");
            if (track.Format is not { SampleRate: > 0, Channels: > 0 } ||
                !Enum.IsDefined(track.Format.Codec) || track.Bitrate < 0)
                throw new ArgumentException("Invalid audio track format or bitrate.");
            if (track.Language is { } language && (language.Length != 3 || !language.All(char.IsAsciiLetter)))
                throw new ArgumentException("Use a three-letter language code.");
            kinds[track.TrackId] = 1;
        }
        return this;
    }

    internal StreamPublishFormat SnapshotTracks()
    {
        ArgumentNullException.ThrowIfNull(AdditionalVideoTracks);
        ArgumentNullException.ThrowIfNull(AdditionalAudioTracks);
        // Freeze even empty caller-owned lists. The track set cannot grow after negotiation.
        var snapshot = this with
        {
            AdditionalVideoTracks = AdditionalVideoTracks.Count == 0 ? [] : Array.AsReadOnly(AdditionalVideoTracks.ToArray()),
            AdditionalAudioTracks = AdditionalAudioTracks.Count == 0 ? [] : Array.AsReadOnly(AdditionalAudioTracks.ToArray())
        };
        return snapshot.ValidateTracks();
    }

    internal bool HasTrack(bool video, byte id)
    {
        if (id == 0) return true;
        if (video)
        {
            for (int i = 0; i < AdditionalVideoTracks.Count; i++)
                if (AdditionalVideoTracks[i].TrackId == id) return true;
        }
        else
        {
            for (int i = 0; i < AdditionalAudioTracks.Count; i++)
                if (AdditionalAudioTracks[i].TrackId == id) return true;
        }
        return false;
    }
}
