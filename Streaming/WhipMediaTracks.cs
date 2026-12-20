namespace HaishinKit.Streaming.WebRtc;

/// <summary>The media kinds requested or accepted for a WHIP publication.</summary>
[Flags]
public enum WhipMediaTracks
{
    None = 0,
    Audio = 1,
    Video = 2,
    AudioVideo = Audio | Video
}
