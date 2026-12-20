using HaishinKit.Mixer.Video;

namespace HaishinKit.Mixer.Screens;

/// <summary>Renders independent NV12 screens on nonzero output tracks. Track zero is the program.</summary>
/// <remarks>Render on the mixer's video thread. Sources remain caller-owned. A frame in progress
/// can still use a previous attachment. Each track uses the mixer canvas dimensions.</remarks>
public sealed class VideoOutputTrackRegistry
{
    private readonly object gate = new();
    private readonly int width, height;
    private readonly Nv12Compositor compositor = new();
    private readonly SortedDictionary<byte, Screen> screens = [];
    private KeyValuePair<byte, Screen>[] snapshot = [];
    private byte[]? scratch;
    private long nextFrame;

    internal VideoOutputTrackRegistry(int width, int height) => (this.width, this.height) = (width, height);

    /// <summary>Replaces the screen for an output track. Pass null to detach it.</summary>
    public void AttachScreen(byte trackId, Screen? screen)
    {
        ArgumentOutOfRangeException.ThrowIfZero(trackId);
        lock (gate)
        {
            if (screen is null) screens.Remove(trackId);
            else screens[trackId] = screen;
            Volatile.Write(ref snapshot, [.. screens]);
        }
    }

    /// <summary>Routes a single object with its own placement and visibility. Pass null to detach it.</summary>
    public void AttachObject(byte trackId, ScreenObject? item) =>
        AttachScreen(trackId, item is null ? null : new Screen([item]));

    /// <summary>Renders one track without publishing. Detached tracks and empty screens produce black.</summary>
    public void Render(byte trackId, long frameIndex, Span<byte> destination)
    {
        ArgumentOutOfRangeException.ThrowIfZero(trackId);
        ArgumentOutOfRangeException.ThrowIfNegative(frameIndex);
        Screen? screen;
        lock (gate) screens.TryGetValue(trackId, out screen);
        compositor.Compose(width, height, screen is null ? [] : screen.VideoAt(frameIndex), destination);
    }

    // A mapped program surface can be borrowed during delivery. Use a separate CPU
    // compositor so rendering an independent screen never re-enters that backend.
    internal void Deliver(IMediaMixerOutput[] outputs, TimeSpan presentationTime, long? frameIndex = null)
    {
        long frame = frameIndex ?? nextFrame;
        nextFrame = frame == long.MaxValue ? 0 : frame + 1;
        foreach (var (id, screen) in Volatile.Read(ref snapshot))
        {
            bool rendered = false;
            foreach (var output in outputs)
            {
                if (output is not IMediaTrackOutput sink || !sink.AcceptsVideoTrack(id)) continue;
                if (!rendered)
                {
                    scratch ??= new byte[Nv12Size.ByteCount(width, height)];
                    compositor.Compose(width, height, screen.VideoAt(frame), scratch);
                    rendered = true;
                }
                sink.OnVideoTrack(id, presentationTime, scratch, width, height);
            }
        }
    }
}
