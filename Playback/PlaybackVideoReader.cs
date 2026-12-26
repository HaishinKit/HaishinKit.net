using HaishinKit.Mixer.Graphics;
using HaishinKit.Mixer.Screens;
using HaishinKit.Streaming;

namespace HaishinKit.Playback;

/// <summary>Reads video for synchronous composition without retaining a new full-sized array per frame.</summary>
/// <remarks>Use a separate reader per consumer. Do not read concurrently. Pixels are valid only until
/// the next Read. Use IStreamPlayback.GetVideo instead for asynchronous or retained frames.</remarks>
public sealed class PlaybackVideoReader
{
    private byte[] pixels = [], alpha = [];
    private ScreenFrame? last, snapshot;

    public ScreenFrame? Read(IStreamPlayback source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source is not IBufferedPlayback buffered)
        {
            // A replacement source may keep returning pictures without a gap.
            Clear();
            return source.GetVideo();
        }
        var frame = buffered.ReadVideo(this);
        // A listener can remain alive indefinitely between publishers.
        if (frame == null) Clear();
        return frame;
    }

    internal void Clear()
    {
        ReleaseLast();
        pixels = alpha = [];
    }

    private void ReleaseLast()
    {
        if (last != null && ReferenceEquals(last, snapshot)) GpuPlaybackDecoderFactory.ReleasePicture(last);
        last = snapshot = null;
    }

    // A reader snapshot has a fresh object per picture, even when the underlying
    // array is reused. Other sources may change pixels or alpha in place.
    internal bool HasStableIdentity(ScreenFrame frame) =>
        frame.Alpha.IsEmpty && (ReferenceEquals(frame, snapshot) || GpuPlaybackDecoderFactory.IsPlaybackImage(frame.Pixels));

    internal ScreenFrame ReadCurrent(ScreenFrame frame, bool reusable)
    {
        // A concurrent GetVideo can permanently withdraw the same frame from reuse.
        if (ReferenceEquals(frame, last)) return snapshot!;
        ReleaseLast();
        if (!reusable) return frame;
        // Keep the native surface available to the compositor. Other readers
        // may advance the presentation clock while this reader still uses it.
        if (GpuPlaybackDecoderFactory.AcquirePicture(frame)) return last = snapshot = frame;
        snapshot = CopyPlanes(frame);
        last = frame;
        return snapshot;
    }

    // Output queues may overwrite the same frame object between reads.
    internal ScreenFrame CopyOutput(ScreenFrame frame)
    {
        ReleaseLast();
        return CopyPlanes(frame);
    }

    private ScreenFrame CopyPlanes(ScreenFrame frame)
    {
        if (pixels.Length != frame.Pixels.Length) pixels = new byte[frame.Pixels.Length];
        frame.Pixels.Span.CopyTo(pixels);
        if (alpha.Length != frame.Alpha.Length) alpha = new byte[frame.Alpha.Length];
        frame.Alpha.Span.CopyTo(alpha);
        return frame with { Pixels = pixels, Alpha = alpha };
    }
}

internal interface IBufferedPlayback
{
    ScreenFrame? ReadVideo(PlaybackVideoReader reader);
    object? ReadVideoIdentity();
}
