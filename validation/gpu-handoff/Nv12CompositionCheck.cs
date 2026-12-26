using System.Runtime.CompilerServices;
using HaishinKit.Codecs;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Mixer.Video;

internal static partial class PlaybackReadbackCheck
{
    static void CheckNv12Composition()
    {
        const int edge = 256, length = edge * edge * 3 / 2;
        var compositor = new Nv12Compositor();
        var output = new byte[length];
        var reference = new byte[length];
        var pixels = new byte[length];
        var alpha = new byte[edge * edge];
        for (int i = 0; i < alpha.Length; ++i) alpha[i] = (byte)i;
        GpuVideoDecoderOutput send = null!;
        VideoLayer latest = default;
        using var decoder = Create((frame, _, _) =>
            latest = new(frame.Pixels, frame.Width, frame.Height, 0, 0, edge, edge),
            (gpu, _) => { send = gpu; return (new Input(), 1); }, length);

        // Even an obscured layer must be validated, but should never force a readback.
        var counters = new Counters();
        using var hidden = new Image(counters);
        send(hidden, TimeSpan.Zero, TimeSpan.Zero);
        Array.Fill(pixels, (byte)72);
        var background = new VideoLayer(pixels, edge, edge, 0, 0, edge, edge);
        var overlay = latest with { Pixels = new byte[hidden.ByteCount], Opacity = 128, DrawWidth = edge / 2 };
        compositor.Compose(edge, edge, [latest, background, overlay], output);
        if (counters.Reads != 0 || output[0] != 36 || output[edge - 1] != 72)
            throw new InvalidDataException("Read a covered NV12 layer or lost a visible overlay.");
        foreach (var invalid in new[] { latest with { X = 1 }, background with { Pixels = output } })
        {
            try
            {
                compositor.Compose(edge, edge, [invalid, background], output);
                throw new InvalidDataException("A covered NV12 layer bypassed validation.");
            }
            catch (ArgumentException) { }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        VideoLayer Push(byte value)
        {
            using var frame = new Picture(edge, value, false, false);
            send(frame, TimeSpan.FromTicks(value), TimeSpan.FromTicks(1));
            var layer = value % 2 == 0 ? latest : latest with
            {
                X = -8, DrawWidth = edge * 2, DrawHeight = edge / 2, Alpha = alpha, Opacity = 153, CornerRadius = 5
            };
            Array.Fill(pixels, value);
            compositor.Compose(edge, edge, [layer with { Pixels = pixels }], reference);
            compositor.Compose(edge, edge, [layer], output);
            if (!output.AsSpan().SequenceEqual(reference))
                throw new InvalidDataException("NV12 playback and array composition disagree.");
            return layer;
        }

        // Mix full-frame copies with scaling and alpha, including owners exposed after composition.
        var held = Push(10);
        var span = Push(11).Pixels.Span;
        using var pin = Push(12).Pixels.Pin();
        WarmComposition(Push);
        GC.Collect();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (byte i = 25; i < 31; ++i) Push(i);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        decoder.Reset();
        if (allocated >= length || span.ContainsAnyExcept((byte)11) || held.Pixels.Span.ContainsAnyExcept((byte)10))
            throw new InvalidDataException($"NV12 composition failed readback reuse or ownership ({allocated} bytes).");
        CheckPin(pin);
        Console.WriteLine($"PASS: NV12 opaque, scaled and masked playback, covered layers, spans and pins, {allocated} B for six frames.");
    }
}
