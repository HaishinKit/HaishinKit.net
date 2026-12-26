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
        using (var decoder = Create((frame, pts, duration) =>
        {
            if (duration != TimeSpan.Zero || frame.Width != 160 || frame.Height != 96 || Math.Abs(frame.Pixels.Span[0] - 128) > 10)
                throw new IOException("Invalid file decoder image.");
            actual.Add(pts.Ticks);
            if (retained == null) { retained = frame; original = frame.Pixels.ToArray(); }
            else if (frame.Pixels.Equals(retained.Pixels)) throw new IOException("Retained pixels were reused.");
        }))
        {
            try { decoder.Push([], TimeSpan.Zero); throw new IOException("Empty input accepted."); } catch (ArgumentException) { }
            try { decoder.Push([0, 0, 1, 0x65, 0x80], TimeSpan.Zero); throw new IOException("Slice without headers accepted."); } catch (InvalidDataException) { }
            decoder.Reset();

            // Append a filler NAL above the LOH threshold without changing the decoded pictures.
            var filler = new byte[96 * 1024];
            filler[2] = 1; filler[3] = 12;
            filler.AsSpan(4).Fill(0xff);
            filler[^1] = 0x80;
            var buffer = new byte[packets.Max(packet => packet.Length) + filler.Length + 2];
            long Decode(ReadOnlySpan<byte> padding, bool explicitDts = true)
            {
                actual.Clear();
                long before = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < packets.Length; i++)
                {
                    var packet = packets[i];
                    var input = buffer.AsSpan(1, packet.Length + padding.Length);
                    packet.CopyTo(input);
                    padding.CopyTo(input[packet.Length..]);
                    TimeSpan? dts = explicitDts ? TimeSpan.FromTicks((i - 1) * 333333L) : null;
                    decoder.Push(input, TimeSpan.FromTicks(i * 333333L), dts);
                    input.Clear();
                }
                decoder.Drain(); decoder.Drain();
                long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                if (!actual.SequenceEqual(Enumerable.Range(0, 24).Select(i => i * 333333L))) throw new IOException("Lost file decoder frames or PTS.");
                if (!retained!.Pixels.Span.SequenceEqual(original)) throw new IOException("Retained frame was mutated.");
                try { decoder.Push(packets[0], TimeSpan.Zero); throw new IOException("Push after Drain accepted."); } catch (InvalidOperationException) { }
                decoder.Reset();
                return allocated;
            }
            Decode([], explicitDts: false); // Warm up the read buffer, output callback and list.
            long regular = Decode([]), padded = Decode(filler);
            Console.WriteLine($"File decoder managed bytes/frame: regular={regular / packets.Length}, padded={padded / packets.Length}");
            if (padded > regular + 1024 * packets.Length) throw new IOException("File decoder allocations grew with input size.");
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
