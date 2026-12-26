using System.Buffers;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Mixer.Screens;
using HaishinKit.Mixer.Video;
using HaishinKit.Streaming;

internal static partial class FrameLifetimeCheck
{
    // Pause while reading a borrowed mask, after obtaining the pixel span.
    sealed class Mask(byte[] bytes) : MemoryManager<byte>
    {
        internal Action? OnRead;
        internal ReadOnlyMemory<byte> Plane => CreateMemory(bytes.Length);
        public override Span<byte> GetSpan() { OnRead?.Invoke(); return bytes; }
        public override MemoryHandle Pin(int index = 0) => throw new NotSupportedException();
        public override void Unpin() { }
        protected override void Dispose(bool disposing) { }
    }

    static void CheckPlaybackRaces()
    {
        using var preview = new VideoPreviewOutput();
        using var screen = new MediaOutputScreenObject();
        CheckPlaybackRaces(preview, () => preview.TryTake(out _, out var frame, out _) ? frame : null,
            preview.Clear, preview.Dispose);
        CheckPlaybackRaces(screen, () => screen.GetFrame(0), screen.Clear, screen.Dispose);
        Console.WriteLine("PASS: borrowed mask failures, concurrent transfer, replacement, clear and disposal during playback copies.");
    }

    static void CheckPlaybackRaces(IStreamPlaybackOutput output, Func<ScreenFrame?> read, Action clear, Action dispose)
    {
        byte[] pixels = [1, 1, 1, 1, 1, 1], alpha = [2, 2, 2, 2];
        var first = new ScreenFrame(pixels, 2, 2, alpha);
        using var mask = new Mask([4, 4, 4, 4]);
        var next = new ScreenFrame(new byte[] { 3, 3, 3, 3, 3, 3 }, 2, 2, mask.Plane);
        void Warm()
        {
            // Leave a pending image and, on the preview, a reusable spare.
            output.OnVideo(first);
            output.OnVideo(first);
        }

        void DuringRead(Action action)
        {
            mask.OnRead = () =>
            {
                if (!Task.Run(action).Wait(TimeSpan.FromSeconds(5)))
                    throw new InvalidDataException("Reading borrowed playback memory blocked the consumer.");
            };
            output.OnVideo(next);
        }

        Warm();
        output.OnVideo(next);
        AssertPlanes(read(), 3, 4);
        Warm();
        output.OnVideo(first with { Format = VideoLayerFormat.Nv12Bt709 });
        if (read()?.Format != VideoLayerFormat.Nv12Bt709)
            throw new InvalidDataException("Changed color format was lost during reuse.");
        Warm();
        output.OnVideo(first with { Alpha = default });
        if (read() is not { Alpha.IsEmpty: true })
            throw new InvalidDataException("Opaque playback reused a stale mask.");

        Warm();
        mask.OnRead = () => throw new IOException();
        try { output.OnVideo(next); throw new InvalidDataException("Lost the mask error."); }
        catch (IOException) { }
        AssertPlanes(read(), 1, 2);

        Warm();
        ScreenFrame? held = null;
        DuringRead(() => held = read());
        AssertPlanes(read(), 3, 4);

        Warm();
        DuringRead(() => output.OnVideo(first with { Format = VideoLayerFormat.Nv12Bt709 }));
        if (read()?.Format != VideoLayerFormat.Nv12Bt709)
            throw new InvalidDataException("A late copy replaced a newer playback format.");
        Warm();
        DuringRead(clear);
        if (read() != null) throw new InvalidDataException("A late copy undid Clear.");
        Warm();
        DuringRead(dispose);
        output.OnVideo(first);
        if (read() != null) throw new InvalidDataException("A late copy undid Dispose.");
        AssertPlanes(held, 1, 2);

        static void AssertPlanes(ScreenFrame? frame, byte pixels, byte alpha)
        {
            if (frame is not { Pixels.Length: 6, Alpha.Length: 4 } ||
                frame.Pixels.Span.ContainsAnyExcept(pixels) || frame.Alpha.Span.ContainsAnyExcept(alpha))
                throw new InvalidDataException($"Expected playback samples {pixels} with mask {alpha}.");
        }
    }
}
