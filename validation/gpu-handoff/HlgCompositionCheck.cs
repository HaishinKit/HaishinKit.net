using System.Runtime.CompilerServices;
using HaishinKit.Codecs;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Mixer.Video;

internal static partial class PlaybackReadbackCheck
{
    static void CheckHlgComposition()
    {
        const int edge = 320, length = edge * edge * 3;
        byte[] pixels = new byte[length], output = new byte[length], expected = new byte[length];
        var background = new VideoLayer(new byte[] { 81, 81, 81, 81, 90, 240 }, 2, 2, 0, 0, edge, edge);
        GpuVideoDecoderOutput send = null!;
        VideoLayer latest = default;
        using var decoder = Create((frame, _, _) =>
            latest = new VideoLayer(frame.Pixels, frame.Width, frame.Height, 0, 0, edge, edge) { Format = frame.Format },
            (gpu, _) => { send = gpu; return (new Input(), 1); }, length);

        // Do not read a covered source or a transparent mask. When made visible,
        // the same source should only need one readback across all row bands.
        var counters = new Counters();
        using var image = new Image(counters);
        send(image, TimeSpan.Zero, TimeSpan.Zero);
        var hlg = new VideoLayer(pixels, edge, edge, 0, 0, edge, edge) { Format = VideoLayerFormat.P010HlgBt2020 };
        var alpha = new byte[image.Width * image.Height];
        P010HlgCompositor.Compose(edge, edge, [latest, hlg, latest with { Alpha = alpha }], output);
        if (counters.Reads != 0) throw new InvalidDataException("HLG read an invisible GPU source.");
        Array.Fill(alpha, (byte)128);
        P010HlgCompositor.Compose(edge, edge, [hlg, latest with { Alpha = alpha }], output);
        if (counters.Reads != 1) throw new InvalidDataException("HLG workers did not share one readback.");

        [MethodImpl(MethodImplOptions.NoInlining)]
        VideoLayer Push(byte value)
        {
            using var frame = new Picture(edge, value, true, false);
            send(frame, TimeSpan.FromTicks(value), TimeSpan.FromTicks(1));
            var layer = value % 2 == 0 ? latest : latest with
            {
                X = -8, DrawWidth = edge * 2, Opacity = 155, CornerRadius = 16
            };
            Array.Fill(pixels, value);
            P010HlgCompositor.Compose(edge, edge, [background, layer with { Pixels = pixels }], expected);
            P010HlgCompositor.Compose(edge, edge, [background, layer], output);
            if (!output.AsSpan().SequenceEqual(expected))
                throw new InvalidDataException("P010 playback and array composition disagree.");
            return layer;
        }

        var held = Push(10);
        var span = Push(11).Pixels.Span;
        using var pin = Push(12).Pixels.Pin();
        WarmComposition(Push);
        GC.Collect();
        // The first readback can occur on any Parallel.For worker.
        long before = GC.GetTotalAllocatedBytes(precise: true);
        for (byte i = 25; i < 33; ++i) Push(i);
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
        decoder.Reset();
        if (allocated >= 2 * length || span.ContainsAnyExcept((byte)11) || held.Pixels.Span.ContainsAnyExcept((byte)10))
            throw new InvalidDataException($"P010 composition failed readback reuse or ownership ({allocated} bytes).");
        CheckPin(pin);
        Console.WriteLine($"PASS: P010 passthrough, scaled SDR/HLG composition, hidden layers, spans and pins, {allocated} B for eight frames.");
    }
}
