namespace HaishinKit.Playback;

/// <summary>Maintains continuous media time when the audio output changes or playback falls back to a clock.</summary>
/// <remarks>Use from the playback thread. Supply elapsed time relative to the active audio output or fallback clock.</remarks>
public sealed class MediaPlaybackClock
{
    private TimeSpan audioOffset;
    private TimeSpan clockOffset;

    public TimeSpan Position { get; private set; }

    /// <summary>Captures the old audio head if known, then sets the origin for the new audio output.</summary>
    public void ReplaceAudio(TimeSpan? previousHead)
    {
        if (previousHead is { } head)
            UpdateFromAudio(head);
        audioOffset = Position;
    }

    /// <summary>Sets the origin for a newly started fallback clock.</summary>
    public void UseClock() => clockOffset = Position;

    /// <summary>Updates the position from the current audio output's playback head.</summary>
    public TimeSpan UpdateFromAudio(TimeSpan head) => Advance(audioOffset + head);

    /// <summary>Updates the position from time elapsed since the fallback clock was started.</summary>
    public TimeSpan UpdateFromClock(TimeSpan elapsed) => Advance(clockOffset + elapsed);

    internal void AdvanceTo(TimeSpan position) => Advance(position);

    public void Reset()
    {
        Position = TimeSpan.Zero;
        audioOffset = TimeSpan.Zero;
        clockOffset = TimeSpan.Zero;
    }

    private TimeSpan Advance(TimeSpan value)
    {
        if (value > Position)
            Position = value;
        return Position;
    }
}
