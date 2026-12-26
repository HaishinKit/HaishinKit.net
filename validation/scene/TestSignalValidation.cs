using System.Security.Cryptography;
using HaishinKit.Mixer;
using HaishinKit.Mixer.Screens;
using HaishinKit.Mixer.Video;

internal static class TestSignalValidation
{
    public static void Run()
    {
        var signal = new TestSignalScreenObject(outputFrameRate: 60);
        var id = Guid.NewGuid();
        var item = signal.CreateScreenObject(id, "Bars", new(4, 8, 320, 320, Fit: true), zIndex: 3)
            with { Opacity = 192, Gain = 0.5f };
        var background = new ScreenObject(Guid.NewGuid(), "Background", new(0, 0, 2, 2),
            Video: _ => new ScreenFrame(new byte[] { 16, 16, 16, 16, 128, 128 }, 2, 2));
        var screen = new Screen([item, background]);
        var layers = screen.VideoAt(0);
        Check(screen.FindChild(id)?.Name == "Bars" && layers.Length == 2 &&
            layers[1] is { X: 4, Y: 78, DrawWidth: 320, DrawHeight: 180, Opacity: 192,
                Format: VideoLayerFormat.Nv12SrgbBt601 }, "placement, fit, z-order or format");
        var first = layers[1].Pixels.ToArray();
        Check(screen.VideoAt(1)[1].Pixels.Span.SequenceEqual(first) &&
            !screen.VideoAt(2)[1].Pixels.Span.SequenceEqual(first), "30 fps pattern on a 60 fps timeline");

        var audio = screen.AudioAt(960, 960);
        short[] expected = new short[1920];
        signal.WriteAudio(960, expected);
        Check(audio.Length == 1 && audio[0] is { Channels: 2, Gain: 0.5f } &&
            audio[0].Samples.Span.SequenceEqual(expected) && expected[2] != expected[3], "stereo sample timing");
        var hidden = new Screen([item with { IsVisible = false }]);
        Check(hidden.VideoAt(3).IsEmpty && hidden.AudioAt(0, 960).Length == 1, "independent video visibility");
        var silent = new Screen([item with { AudioMuted = true }]);
        Check(silent.VideoAt(3).Length == 1 && silent.AudioAt(0, 960).IsEmpty, "independent audio mute");
        Check(screen.RemoveChild(id) && screen.VideoAt(4).Length == 1 && screen.AudioAt(0, 960).IsEmpty,
            "removing a signal must stop both streams");
        Check(new TestSignal().GetVideo(0).Pixels.Span.SequenceEqual(first), "original mixer API");
        CheckFrameLabels(signal);
        Console.WriteLine("PASS: screen test signal placement, cadence, stereo timing, visibility, mute and removal");
    }

    private static void CheckFrameLabels(TestSignalScreenObject signal)
    {
        // Luma rows covering the original full-size and compact labels.
        static string LabelHash(ScreenFrame frame) =>
            Convert.ToHexString(SHA256.HashData(frame.Pixels.Span.Slice(28 * frame.Width, 28 * frame.Width)));

        var frame = signal.GetVideo(0);
        Check(LabelHash(frame) == "91890938CC61FE756FB5EC8C9181128A29B11823A2A3B20B4F5E297BDEA7054B",
            "first frame label");
        var fastest = new TestSignalScreenObject(outputFrameRate: 1, patternFrameRate: 240);
        Check(LabelHash(fastest.GetVideo(long.MaxValue)) == "CACB39C0E2F663EE40331C35930B4BF04A7C3D5CE0661B700361CB816C76712A",
            "largest pattern index label");

        // Advance by two ticks on the 60 fps timeline so every call redraws the label.
        const int warmup = 32, frames = 256;
        for (int i = 0; i < warmup; i++) signal.GetVideo(2 * i);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = warmup; i < warmup + frames; i++)
            Check(ReferenceEquals(signal.GetVideo(2 * i), frame), "frame reuse");
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Check(allocated == 0, $"labeled video allocated {allocated} bytes");
        Console.WriteLine($"PASS: test signal labels and frame reuse, {allocated} B / {frames} frames");
    }

    private static void Check(bool passed, string message)
    {
        if (!passed) throw new InvalidOperationException("Test signal: " + message);
    }
}
