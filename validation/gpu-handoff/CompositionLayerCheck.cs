#if !WINDOWS
using System.Buffers;
using HaishinKit.Mixer.Graphics;

internal static unsafe class CompositionLayerCheck
{
    internal static void Run()
    {
        using var image = new Image(new Counters());
        var layer = new GpuVideoLayer(image, -6, 2, 24, 12, 191);
        int* layout = stackalloc int[10];
        new Span<int>(layout, 10).Fill(-1);
        NativeCompositionLayers.WriteRect(layout, layer);
        if (NativeCompositionLayers.RectLength != 5 ||
            !new ReadOnlySpan<int>(layout, 10).SequenceEqual([-6, 2, 24, 12, 191, -1, -1, -1, -1, -1]))
            throw new InvalidDataException("Incorrect layer rectangle or overwritten scene fields.");

        // Metal rents lazily, VA reuses the same per-layer slots across submissions.
        foreach (var scratch in new MemoryHandle[]?[] { null, new MemoryHandle[2] })
        {
            using var mask = new Mask();
            using var failure = new Mask { Fail = true };
            using var missing = new Mask { NullPointer = true };
            ReadOnlyMemory<byte> alpha = mask.Memory[1..];
            void Submit(ReadOnlyMemory<byte> first, ReadOnlyMemory<byte> second)
            {
                var pins = new NativeCompositionLayers(2, scratch);
                try
                {
                    byte* a = pins.PinAlpha(0, first);
                    byte* b = pins.PinAlpha(1, second);
                    fixed (byte* input = alpha.Span)
                        if (a != (first.IsEmpty ? null : input) || b != (second.Equals(alpha) ? input : null))
                            throw new InvalidDataException("Stale mask pointer or copied alpha.");
                }
                finally
                {
                    if (scratch == null) pins.Dispose();
                    else { pins.Unpin(0); pins.Unpin(1); }
                }
            }
            Submit(alpha, default);
            Submit(default, alpha);
            Submit(default, default);
            if (mask.Pins != 2 || mask.Releases != 2) throw new InvalidDataException("Incorrect mask reuse.");
            try { Submit(alpha, failure.Memory[1..]); throw new InvalidDataException("Missing pin failure."); }
            catch (IOException error) when (error == failure.Error) { }
            if (mask.Pins != 3 || mask.Releases != 3 || failure.Pins != 1 || failure.Releases != 0)
                throw new InvalidDataException("Incorrect cleanup after the second Pin failed.");
            Submit(alpha, missing.Memory[1..]);
            Submit(default, alpha);
            if (mask.Pins != 5 || mask.Releases != 5 || missing.Releases != 1)
                throw new InvalidDataException("Null pin leaked or prevented reuse.");
        }
        Console.WriteLine("PASS: native rectangles and zero-copy alpha pin lifetime across reuse, null and throwing pins.");
    }

    private sealed class Mask : MemoryManager<byte>
    {
        readonly byte[] data = GC.AllocateArray<byte>(257, pinned: true);
        internal int Pins, Releases;
        internal bool Fail, NullPointer;
        internal readonly IOException Error = new("Pin failed.");
        public override Span<byte> GetSpan() => data;
        public override MemoryHandle Pin(int elementIndex = 0)
        {
            Pins++;
            if (Fail) throw Error;
            fixed (byte* bytes = data) return new(NullPointer ? null : bytes + elementIndex, default, this);
        }
        public override void Unpin() => Releases++;
        protected override void Dispose(bool disposing) { }
    }
}
#endif
