using HaishinKit.Mixer.Graphics;
using HaishinKit.Streaming;
using HaishinKit.Playback;

namespace HaishinKit.Mixer.Screens;

/// <summary>Places decoded video from a playback session on a screen without consuming its audio.</summary>
/// <remarks>Pass an existing playback source to sample its current video, or use the parameterless
/// constructor and register the object as a playback output for callback delivery. Use one delivery
/// mode per object. The caller owns the session, its audio clock and any output registration.</remarks>
public sealed class MediaOutputScreenObject : IBufferedVideoOutput, IDisposable
{
    public const string TypeIdentifier = "media";
    readonly object gate = new();
    IStreamPlayback? source;
    ScreenFrame? delivered;
    PlaybackCopy? unread;
    WeakReference<ScreenFrame>? lastBufferedFrame;
    long version;
    bool disposed;

    /// <summary>Creates a callback target for RegisterPlaybackOutput.</summary>
    public MediaOutputScreenObject() { }

    /// <summary>Samples a caller-owned playback source. No connection or worker is started.</summary>
    public MediaOutputScreenObject(IStreamPlayback source) =>
        this.source = source ?? throw new ArgumentNullException(nameof(source));

    public IStreamPlayback? Source { get { lock (gate) return source; } }

    /// <summary>Returns no frame while the source is empty or after the object is detached.
    /// A callback frame returned here remains readable across later deliveries.</summary>
    public ScreenFrame? GetFrame(long frameIndex)
    {
        lock (gate)
        {
            if (source != null) return source.GetVideo();
            unread = null;
            return delivered;
        }
    }

    /// <summary>Samples video for synchronous composition. Use one reader per consumer.
    /// Finish reading both planes before the next use of the reader.</summary>
    public ScreenFrame? ReadFrame(PlaybackVideoReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        lock (gate)
        {
            if (source != null) return reader.Read(source);
            if (delivered != null) return reader.CopyOutput(delivered);
            reader.Clear();
            return null;
        }
    }

    public ScreenObject CreateScreenObject(Guid id, string name, ScreenPlacement placement, int zIndex = 0) =>
        new(id, name, placement, Video: GetFrame, ZIndex: zIndex);

    void IStreamPlaybackOutput.OnVideo(ScreenFrame frame) => StoreVideo(frame, buffered: false);

    // Only SDK snapshots with stable picture identity qualify. A reader may recycle
    // its pixel array for the next picture, and alpha may be updated independently.
    void IBufferedVideoOutput.OnBufferedVideo(ScreenFrame frame) => StoreVideo(frame, buffered: frame.Alpha.IsEmpty);

    void StoreVideo(ScreenFrame frame, bool buffered)
    {
        long request;
        lock (gate)
        {
            if (disposed) return;
            if (source != null) throw new InvalidOperationException("A pull source cannot receive playback callbacks.");
            request = ++version;
            if (buffered && lastBufferedFrame != null && lastBufferedFrame.TryGetTarget(out var last) &&
                ReferenceEquals(frame, last)) return;
        }

        // Reading either borrowed plane may block or reenter this object.
        using var pixels = GpuPlaybackDecoderFactory.BorrowPixels(frame.Pixels);
        var alpha = frame.Alpha.Span;
        lock (gate)
        {
            if (request != version) return;
            // GetFrame cannot expose an unread picture during the overwrite.
            var copy = PlaybackCopy.Copy(frame, pixels.Span, alpha, unread);
            unread = copy;
            delivered = copy.Frame;
            if (!buffered) lastBufferedFrame = null;
            else if (lastBufferedFrame == null) lastBufferedFrame = new(frame);
            else lastBufferedFrame.SetTarget(frame);
        }
    }

    void IStreamPlaybackOutput.OnAudio(long firstSample, ScreenAudioFrame frame) { }

    /// <summary>Clears a stopped callback stream's last frame before reconnecting.</summary>
    public void Clear()
    {
        lock (gate) ClearLocked();
    }

    void ClearLocked()
    {
        ++version;
        lastBufferedFrame = null;
        unread = null;
        delivered = null;
    }

    /// <summary>Detaches the video and ignores late callbacks. Unregister outputs on the owning session.</summary>
    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            source = null;
            ClearLocked();
        }
    }
}
