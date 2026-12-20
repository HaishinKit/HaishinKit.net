using HaishinKit.Mixer.Screens;

namespace HaishinKit.Streaming;

/// <summary>Reads decoded media from a protocol-specific playback source.</summary>
public interface IStreamPlayback : IAsyncDisposable
{
    /// <summary>Reads the current video frame, or null when no frame is ready.</summary>
    ScreenFrame? GetVideo();

    /// <summary>Reads decoded audio for the caller's sample timeline, or null when no block is ready.</summary>
    ScreenAudioFrame? GetAudio(long firstSample, int samplesPerChannel);
}

/// <summary>Receives decoded media from a playback session.</summary>
/// <remarks>Copy payloads before returning if they must outlive the callback.</remarks>
public interface IStreamPlaybackOutput
{
    void OnVideo(ScreenFrame frame);
    void OnAudio(long firstSample, ScreenAudioFrame frame);
}

internal interface IManagedPlaybackClock
{
    ScreenAudioFrame? GetManagedAudio(long firstSample, int samplesPerChannel);
}
