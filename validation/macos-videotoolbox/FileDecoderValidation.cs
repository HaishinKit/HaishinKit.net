using HaishinKit.Codecs;
using HaishinKit.Mixer.Screens;
using HaishinKit.Streaming;

static class FileDecoderValidation
{
    public static void Run()
    {
        var pixels = Enumerable.Repeat((byte)128, 160 * 96 * 3 / 2).ToArray();
        using var encoder = VideoCodec.CreateEncoder(VideoStreamCodec.H264AnnexB, new(160, 96, 30, 400000), factoryIdentifier: "video-toolbox");
        var packets = Enumerable.Range(0, 24).Select(i => encoder.Encode(pixels, i * 333333L, 333333).Single().Data).ToArray();
        IVideoDecoder Create(VideoDecoderOutput output) => VideoCodecRegistry.Shared.CreateDecoder(VideoStreamCodec.H264AnnexB, output, "video-toolbox-file");
        var actual = new List<long>();
        ScreenFrame? retained = null; byte[]? original = null;
        using (var decoder = Create((frame, pts, _) =>
        {
            if (frame.Width != 160 || frame.Height != 96 || Math.Abs(frame.Pixels.Span[0] - 128) > 10)
                throw new IOException("Invalid file decoder image.");
            actual.Add(pts.Ticks);
            if (retained == null) { retained = frame; original = frame.Pixels.ToArray(); }
        }))
        {
            for (int run = 0; run < 2; run++)
            {
                actual.Clear();
                for (int i = 0; i < packets.Length; i++) decoder.Push(packets[i], TimeSpan.FromTicks(i * 333333L));
                decoder.Drain(); decoder.Drain();
                if (!actual.SequenceEqual(Enumerable.Range(0, 24).Select(i => i * 333333L))) throw new IOException("Lost file decoder frames or PTS.");
                if (!retained!.Pixels.Span.SequenceEqual(original)) throw new IOException("Retained frame was mutated.");
                try { decoder.Push(packets[0], TimeSpan.Zero); throw new IOException("Push after Drain accepted."); } catch (InvalidOperationException) { }
                decoder.Reset();
            }
            decoder.Dispose();
            try { decoder.Reset(); throw new IOException("Reset after disposal accepted."); } catch (ObjectDisposedException) { }
        }
        foreach (bool dispose in new[] { false, true })
        {
            IVideoDecoder? decoder = null; int callbacks = 0;
            decoder = Create((_, _, _) => { callbacks++; if (dispose) decoder!.Dispose(); else decoder!.Reset(); });
            decoder.Push(packets[0], TimeSpan.Zero);
            try { decoder.Drain(); } catch (ObjectDisposedException) when (dispose) { }
            decoder.Dispose();
            if (callbacks != 1) throw new IOException("Callback lifecycle emitted stale frames.");
        }
        Console.WriteLine("PASS file decoder: ordered frames/PTS, retained pixels, Drain/Reset, disposed guards and reentrant callbacks");
    }
}
