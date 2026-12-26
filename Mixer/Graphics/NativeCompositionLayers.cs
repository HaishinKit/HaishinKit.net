#if !WINDOWS
using System.Buffers;

namespace HaishinKit.Mixer.Graphics;

// Metal and VA share the five leading integers. Each bridge owns its surface
// references and any extra fields for masks, color and rounded corners.
internal unsafe ref struct NativeCompositionLayers(int count, MemoryHandle[]? scratch = null)
{
    internal const int RectLength = 5;
    private MemoryHandle[]? pins = scratch;
    private readonly bool pooled = scratch == null;

    internal static void WriteRect(int* rect, in GpuVideoLayer layer)
    {
        rect[0] = layer.X;
        rect[1] = layer.Y;
        rect[2] = layer.DrawWidth;
        rect[3] = layer.DrawHeight;
        rect[4] = layer.Opacity;
    }

    internal byte* PinAlpha(int index, ReadOnlyMemory<byte> alpha)
    {
        if (alpha.IsEmpty) return null;
        if (pins == null)
        {
            pins = ArrayPool<MemoryHandle>.Shared.Rent(count);
            // Unmasked slots and slots after a failed Pin must be safe to dispose.
            pins.AsSpan(0, count).Clear();
        }
        pins[index] = alpha.Pin();
        return (byte*)pins[index].Pointer;
    }

    // VA releases each pin immediately after its surface. Metal releases all
    // surfaces first, then all pins, including on partial submission.
    internal void Unpin(int index) => pins![index].Dispose();

    public void Dispose()
    {
        if (pins == null) return;
        for (int i = 0; i < count; i++) Unpin(i);
        if (pooled) ArrayPool<MemoryHandle>.Shared.Return(pins, clearArray: true);
        pins = null;
    }
}
#endif
