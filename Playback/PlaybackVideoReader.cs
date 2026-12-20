using HaishinKit.Mixer.Screens;
using HaishinKit.Streaming;

namespace HaishinKit.Playback;

/// <summary>Reads video for synchronous composition without retaining a new full-sized array per frame.</summary>
/// <remarks>Use a separate reader per consumer. Do not read concurrently. Pixels are valid only until
/// the next Read. Use IStreamPlayback.GetVideo instead for asynchronous or retained frames.</remarks>
public sealed class PlaybackVideoReader
{
    private byte[] pixels = [];
    private ScreenFrame? last, snapshot;

    public ScreenFrame? Read(IStreamPlayback source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var frame = source is IBufferedPlayback buffered ? buffered.ReadVideo(this) : source.GetVideo();
        // A listener can remain alive indefinitely between publishers.
        if (frame == null && last != null)
        {
            last = snapshot = null;
            pixels = [];
        }
        return frame;
    }

    internal ScreenFrame ReadCurrent(ScreenFrame frame, bool reusable)
    {
        // A concurrent GetVideo can permanently withdraw the same frame from reuse.
        if (ReferenceEquals(frame, last)) return snapshot!;
        if (!reusable) return frame;
        if (pixels.Length != frame.Pixels.Length) pixels = new byte[frame.Pixels.Length];
        frame.Pixels.Span.CopyTo(pixels);
        last = frame;
        return snapshot = frame with { Pixels = pixels };
    }
}

internal interface IBufferedPlayback
{
    ScreenFrame? ReadVideo(PlaybackVideoReader reader);
    object? ReadVideoIdentity();
}
