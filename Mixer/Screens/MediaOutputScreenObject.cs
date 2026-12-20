using HaishinKit.Streaming;

namespace HaishinKit.Mixer.Screens;

/// <summary>Places decoded video from a playback session on a screen without consuming its audio.</summary>
/// <remarks>Pass an existing playback source to sample its current video, or use the parameterless
/// constructor and register the object as a playback output for callback delivery. Use one delivery
/// mode per object. The caller owns the session, its audio clock and any output registration.</remarks>
public sealed class MediaOutputScreenObject : IStreamPlaybackOutput, IDisposable
{
    public const string TypeIdentifier = "media";
    readonly object gate = new();
    IStreamPlayback? source;
    ScreenFrame? delivered;
    bool disposed;

    /// <summary>Creates a callback target for RegisterPlaybackOutput.</summary>
    public MediaOutputScreenObject() { }

    /// <summary>Samples a caller-owned playback source. No connection or worker is started.</summary>
    public MediaOutputScreenObject(IStreamPlayback source) =>
        this.source = source ?? throw new ArgumentNullException(nameof(source));

    public IStreamPlayback? Source { get { lock (gate) return source; } }

    /// <summary>Returns no frame while the source is empty or after the object is detached.</summary>
    public ScreenFrame? GetFrame(long frameIndex)
    {
        lock (gate) return source is null ? delivered : source.GetVideo();
    }

    public ScreenObject CreateScreenObject(Guid id, string name, ScreenPlacement placement, int zIndex = 0) =>
        new(id, name, placement, Video: GetFrame, ZIndex: zIndex);

    void IStreamPlaybackOutput.OnVideo(ScreenFrame frame)
    {
        lock (gate)
        {
            if (disposed) return;
            if (source != null) throw new InvalidOperationException("A pull source cannot receive playback callbacks.");
            // Playback output buffers are borrowed only until the callback returns.
            delivered = frame with { Pixels = frame.Pixels.ToArray(), Alpha = frame.Alpha.ToArray() };
        }
    }

    void IStreamPlaybackOutput.OnAudio(long firstSample, ScreenAudioFrame frame) { }

    /// <summary>Clears a stopped callback stream's last frame before reconnecting.</summary>
    public void Clear()
    {
        lock (gate) delivered = null;
    }

    /// <summary>Detaches the video and ignores late callbacks. Unregister outputs on the owning session.</summary>
    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            source = null;
            delivered = null;
        }
    }
}
