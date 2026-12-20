using System.Runtime.InteropServices;
using HaishinKit.Mixer.Audio;
using HaishinKit.Mixer.Video;

namespace HaishinKit.Mixer.Screens;

/// <summary>Resolves scene objects into video layers and time-aligned PCM tracks.</summary>
/// <remarks>Use on one rendering thread. The caller owns timing, capture, and output delivery.</remarks>
public sealed class Screen
{
    private readonly object objectsGate = new();
    private ScreenObject[] objects;
    private readonly List<VideoLayer> layers;
    private readonly List<AudioTrack> tracks;

    public Screen(IEnumerable<ScreenObject> objects)
    {
        this.objects = objects.OrderBy(item => item.ZIndex).ToArray();
        if (this.objects.Any(item => item.Id == Guid.Empty) ||
            this.objects.Select(item => item.Id).Distinct().Count() != this.objects.Length)
            throw new ArgumentException("Scene objects must have unique, non-empty IDs.", nameof(objects));
        layers = new List<VideoLayer>(this.objects.Length);
        tracks = new List<AudioTrack>(this.objects.Length);
    }

    /// <summary>Returns the current number of scene objects.</summary>
    public int ChildCount => Volatile.Read(ref objects).Length;

    /// <summary>Finds a direct child by its scene ID.</summary>
    public ScreenObject? FindChild(Guid id) =>
        Array.Find(Volatile.Read(ref objects), child => child.Id == id);

    /// <summary>Adds a child. Children at the same Z index retain insertion order.</summary>
    public void AddChild(ScreenObject child)
    {
        ArgumentNullException.ThrowIfNull(child);
        if (child.Id == Guid.Empty)
            throw new ArgumentException("Scene objects must have non-empty IDs.", nameof(child));

        lock (objectsGate)
        {
            if (FindChild(child.Id) is not null)
                throw new ArgumentException("A child with this ID already exists.", nameof(child));

            Volatile.Write(ref objects, objects.Append(child).OrderBy(item => item.ZIndex).ToArray());
        }
    }

    /// <summary>Removes a direct child. An in-progress frame can still use the previous scene.</summary>
    public bool RemoveChild(Guid id)
    {
        lock (objectsGate)
        {
            int index = Array.FindIndex(objects, child => child.Id == id);
            if (index < 0)
                return false;

            Volatile.Write(ref objects, [.. objects.AsSpan(0, index), .. objects.AsSpan(index + 1)]);
            return true;
        }
    }

    /// <summary>Moves a direct child in front of all other children.</summary>
    public bool BringChildToFront(Guid id) => MoveChild(id, front: true);

    /// <summary>Moves a direct child behind all other children.</summary>
    public bool SendChildToBack(Guid id) => MoveChild(id, front: false);

    private bool MoveChild(Guid id, bool front)
    {
        lock (objectsGate)
        {
            int index = Array.FindIndex(objects, child => child.Id == id);
            if (index < 0)
                return false;
            int target = front ? objects.Length - 1 : 0;
            if (index == target)
                return true;

            var child = objects[index] with { ZIndex = objects[target].ZIndex };
            ScreenObject[] others = [.. objects.AsSpan(0, index), .. objects.AsSpan(index + 1)];
            Volatile.Write(ref objects, front ? [.. others, child] : [child, .. others]);
            return true;
        }
    }

    /// <summary>Returns layers back-to-front. The span is valid until the next video call.</summary>
    public ReadOnlySpan<VideoLayer> VideoAt(long frameIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(frameIndex);
        layers.Clear();
        foreach (ScreenObject item in Volatile.Read(ref objects))
        {
            if (TryResolveVideo(item, frameIndex, out var layer))
                layers.Add(layer);
        }
        return CollectionsMarshal.AsSpan(layers);
    }

    /// <summary>Returns tracks for one PCM block. Visibility is independent of audio mute.</summary>
    public ReadOnlySpan<AudioTrack> AudioAt(long firstSample, int samplesPerChannel)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(firstSample);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(samplesPerChannel);
        tracks.Clear();
        foreach (ScreenObject item in Volatile.Read(ref objects))
        {
            if (TryResolveAudio(item, firstSample, samplesPerChannel, out var track))
                tracks.Add(track);
        }
        return CollectionsMarshal.AsSpan(tracks);
    }

    internal static bool TryResolveVideo(ScreenObject item, long frameIndex, out VideoLayer layer)
    {
        layer = default;
        if (!item.IsVisible || item.Opacity == 0 || item.Video?.Invoke(frameIndex) is not { } frame)
            return false;
        ScreenPlacement bounds = item.Placement.Resolve(frame.Width, frame.Height);
        layer = new VideoLayer(frame.Pixels, frame.Width, frame.Height, bounds.X, bounds.Y,
            bounds.Width, bounds.Height, item.Opacity, frame.Alpha)
        {
            Format = frame.Format,
            CornerRadius = item.CornerRadius,
            ClipSize = bounds.ClipSize
        };
        return true;
    }

    internal static bool TryResolveAudio(ScreenObject item, long firstSample, int samplesPerChannel, out AudioTrack track)
    {
        track = default;
        if (item.AudioMuted || item.Gain == 0 || item.Audio?.Invoke(firstSample, samplesPerChannel) is not { } frame)
            return false;
        track = new AudioTrack(frame.Samples, frame.Channels, item.Gain, LeftChannel: item.LeftChannel,
            RightChannel: item.RightChannel);
        return true;
    }
}
