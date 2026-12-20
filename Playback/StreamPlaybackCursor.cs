using HaishinKit.Mixer.Screens;
using HaishinKit.Streaming;

namespace HaishinKit.Playback;

/// <summary>Optional, bounded catch-up behavior for a decoded stream consumer.</summary>
[Flags]
public enum PlaybackCatchUpPolicy
{
    None = 0,
    /// <summary>Before the first audio block, read one extra block if video is ready and audio is missing.</summary>
    MissingStartupAudio = 1,
    /// <summary>While draining muted playback, read an extra block after ten repeated video frames.</summary>
    RepeatedPausedVideo = 2
}

/// <summary>Maintains the consumer's audio timeline across decoded stream replacement.</summary>
/// <remarks>
/// Call from one consumer, or serialize calls with source replacement and disposal.
/// This cursor does not own or dispose the playback source. Each read advances by one
/// 960-sample block (20 ms at 48 kHz). Catch-up reads are bounded to one extra block.
/// </remarks>
public sealed class StreamPlaybackCursor
{
    IStreamPlayback? source;
    PlaybackCatchUpPolicy policy;
    long offset;
    bool receivedAudio;
    object? pausedFrame;
    int repeatedTicks;

    public IStreamPlayback? Source => source;
    public long NextAudioSample => offset;

    /// <summary>Selects a source, resetting the timeline only when its identity or policy changes.</summary>
    /// <remarks>SRT listeners catch up at startup and RTMP receivers catch up during muted draining on all platforms.</remarks>
    public void Select(IStreamPlayback? playback, PlaybackCatchUpPolicy? catchUp = null)
    {
        var selectedPolicy = catchUp ?? DefaultPolicy(playback);
        if (ReferenceEquals(source, playback) && policy == selectedPolicy) return;
        source = playback;
        policy = selectedPolicy;
        Reset();
    }

    /// <summary>Resets this consumer's timeline without changing or disposing the selected source.</summary>
    public void Reset()
    {
        offset = 0;
        receivedAudio = false;
        Resume();
    }

    /// <summary>Leaves muted draining, clearing its repeated-frame history.</summary>
    public void Resume()
    {
        pausedFrame = null;
        repeatedTicks = 0;
    }

    // Only test readiness and identity here. Exposing the pixels would prevent reuse
    // of every drained frame, even when no layer displays the receiver.
    internal static object? VideoIdentity(IStreamPlayback? playback) =>
        playback is IBufferedPlayback buffered ? buffered.ReadVideoIdentity() : playback?.GetVideo();

    /// <summary>Reads the next audio block. A present block, including silence, ends startup catch-up.</summary>
    public ScreenAudioFrame? ReadAudio()
    {
        if (source is null) return null;
        var block = ReadBlock();
        if (!receivedAudio && block is null && (policy & PlaybackCatchUpPolicy.MissingStartupAudio) != 0
            && VideoIdentity(source) is not null)
            block = ReadBlock();
        receivedAudio |= block is not null;
        return block;
    }

    /// <summary>Advances playback while its preview/audio is paused, discarding decoded PCM.</summary>
    public void Drain()
    {
        var pcm = ReadAudio();
        var frame = VideoIdentity(source);
        if ((policy & PlaybackCatchUpPolicy.RepeatedPausedVideo) != 0 && pcm is not null &&
            frame is not null && ReferenceEquals(frame, pausedFrame))
        {
            if (++repeatedTicks == 10)
            {
                ReadAudio();
                repeatedTicks = 0;
            }
        }
        else repeatedTicks = 0;
        pausedFrame = frame;
    }

    ScreenAudioFrame? ReadBlock()
    {
        long next = checked(offset + 960);
        var block = source!.GetAudio(offset, 960);
        offset = next;
        return block;
    }

    static PlaybackCatchUpPolicy DefaultPolicy(IStreamPlayback? playback) => playback switch
    {
        StreamSession session => session.CatchUpPolicy,
        IPlaybackPolicy source => source.CatchUpPolicy,
        _ => PlaybackCatchUpPolicy.None
    };
}

internal interface IPlaybackPolicy
{
    PlaybackCatchUpPolicy CatchUpPolicy { get; }
}
