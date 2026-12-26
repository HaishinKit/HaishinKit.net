using HaishinKit.Mixer.Screens;
using HaishinKit.Streaming;

namespace HaishinKit.Playback;

// One reader per synchronous delivery loop. Keep the original GetManagedAudio
// signature so either side can be loaded with an older protocol or base DLL.
internal sealed class PlaybackAudioReader(IManagedPlaybackClock source)
{
    // Only the direct, synchronous hop through the built-in protocol uses this
    // slot. ReadAudio consumes it before taking locks or consulting the clock.
    // The buffer belongs to the loop and follows it across thread switches.
    [ThreadStatic] private static PlaybackAudioReader? pending;
    private short[]? buffer;

    internal ScreenAudioFrame? Read(long firstSample, int count)
    {
        pending = this;
        try { return source.GetManagedAudio(firstSample, count); }
        finally { pending = null; }
    }

    internal static PlaybackAudioReader? TakePending()
    {
        var reader = pending;
        pending = null;
        return reader;
    }

    internal void Clear() => buffer = null;

    internal short[] Prepare(int length)
    {
        if (buffer?.Length == length)
        {
            // Missing intervals must still be silent, including gaps between packets.
            Array.Clear(buffer);
            return buffer;
        }
        var samples = new short[length];
        // Keep at most one block of up to 64 KiB per playback loop.
        buffer = length <= 32 * 1024 ? samples : null;
        return samples;
    }
}
