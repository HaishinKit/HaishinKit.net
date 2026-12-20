namespace HaishinKit.Mixer.Screens;

/// <summary>Routes logical video tracks independently of scene layout. The host owns sources and their lifetimes.</summary>
public sealed class VideoTrackRegistry
{
    readonly object gate = new();
    readonly Dictionary<int, Entry> sources = [];
    sealed class Entry(ScreenVideoSource source)
    {
        readonly object gate = new();
        long? frame;
        ScreenFrame? latest;
        public ScreenFrame? Read(long index)
        {
            lock (gate)
            {
                if (frame != index) { latest = source(index); frame = index; }
                return latest;
            }
        }
    }
    public static void ValidateTrack(int track)
    {
        if (track < 0) throw new ArgumentOutOfRangeException(nameof(track), "Use a nonnegative track ID.");
    }
    /// <summary>Replaces a source, or unbinds a track. Existing scene references remain valid.</summary>
    public void AttachVideo(int track, ScreenVideoSource? source)
    {
        ValidateTrack(track);
        lock (gate)
        {
            if (source is null) sources.Remove(track);
            else sources[track] = new(source);
        }
    }
    /// <summary>Returns one shared frame per track/frame index, including a cached missing frame.</summary>
    public ScreenFrame? GetVideo(int track, long frameIndex)
    {
        ValidateTrack(track);
        ArgumentOutOfRangeException.ThrowIfNegative(frameIndex);
        Entry? entry;
        lock (gate) sources.TryGetValue(track, out entry);
        return entry?.Read(frameIndex);
    }
    /// <summary>Creates a scene reference that follows future source replacements and unbinding.</summary>
    public ScreenVideoSource Source(int track)
    {
        ValidateTrack(track);
        return frame => GetVideo(track, frame);
    }
    public void Clear() { lock (gate) sources.Clear(); }
}
