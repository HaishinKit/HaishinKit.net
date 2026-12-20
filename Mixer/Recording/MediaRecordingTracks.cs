namespace HaishinKit.Mixer.Recording;

/// <summary>Tracks to encode in a local recording. A disabled track does not open an encoder.</summary>
[Flags]
public enum MediaRecordingTracks
{
    Audio = 1,
    Video = 2,
    AudioVideo = Audio | Video
}

// A session can close normally after the mixer or queue failed. Do not publish the staging file then.
internal interface IAbortableRecording
{
    bool Saved { get; }
    void Abort();
}
