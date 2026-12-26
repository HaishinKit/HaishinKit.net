using HaishinKit.Mixer.Video;

namespace HaishinKit.Mixer.Graphics;

// A single synchronous composition owns the retained decoder images and uploads.
// The source pixels and masks stay borrowed. Empty slots can be filled by a later upload.
internal readonly ref struct OwnedGpuLayers
{
    readonly ReadOnlySpan<VideoLayer> source;
    readonly Span<GpuVideoLayer> slots;

    internal OwnedGpuLayers(ReadOnlySpan<VideoLayer> source, Span<GpuVideoLayer> scratch)
    {
        this.source = source;
        slots = scratch[..source.Length];
        // Pooled descriptors may contain references belonging to a previous renter.
        slots.Clear();
    }

    internal ReadOnlySpan<GpuVideoLayer> Layers => slots;

    internal bool TryRetain(int index)
    {
        if (GpuPlaybackDecoderFactory.Retain(source[index]) is not { } image) return false;
        Adopt(index, image);
        return true;
    }

    // Takes ownership even if constructing the layer fails (e.g. wrong upload dimensions).
    internal void Adopt(int index, GpuVideoFrame image)
    {
        try
        {
            ref var slot = ref slots[index];
            if (slot.Frame != null) throw new InvalidOperationException("GPU layer already has an image.");
            slot = new(image, source[index]);
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        foreach (ref var slot in slots)
        {
            var image = slot.Frame;
            slot = default;
            image?.Dispose();
        }
    }
}
