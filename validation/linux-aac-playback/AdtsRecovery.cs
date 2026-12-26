using HaishinKit.Playback;

static class AdtsRecovery
{
    private static readonly TimeSpan Start = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan Later = TimeSpan.FromSeconds(2);

    public static void Verify()
    {
        VerifyFragments();
        VerifyRecovery();
        VerifyClock();
        VerifyInvalid();
        Console.WriteLine("ADTS sync, PES fragments, CRC, frame limits and AAC-LC timing passed.");
    }

    private static void VerifyFragments()
    {
        byte[] next = Frame(43);
        foreach (bool crc in new[] { false, true })
        {
            byte[] frame = Frame(42, crc: crc, payload: 20);
            for (int split = 1; split < frame.Length; split++)
            {
                var sink = new DecodedMediaPlayback();
                using var parser = new AdtsAacPlayback(sink);
                parser.Push(frame.AsSpan(0, split), Start);
                parser.Push(frame.AsSpan(split), Later);
                Require(sink.Frames is [{ Value: 42, Length: 20 }] && sink.Frames[0].Pts == Start,
                    "A single split frame should play immediately with its original PTS.");
                parser.Push(next, null);
                Require(sink.Frames is [_, { Value: 43 }] && sink.Frames[1].Pts == Later,
                    "A PTS in the middle of a frame belongs to the next frame.");
            }
        }

        var empty = new DecodedMediaPlayback();
        using var pending = new AdtsAacPlayback(empty);
        pending.Push([], Start);
        pending.Push([], Later);
        pending.Push([], null);
        pending.Push(next, null);
        pending.Push([], Later);
        pending.Push(next.AsSpan(0, 3), Start);
        pending.Push([], Later);
        pending.Push([.. next[3..], .. next], null);
        Require(empty.Frames.Select(f => f.Pts).SequenceEqual([Later, Start, Later]),
            "An empty PES lost or overrode a newer timestamp.");

        var output = new DecodedMediaPlayback();
        using var fragmented = new AdtsAacPlayback(output);
        byte[] maximum = Frame(44, payload: 8191 - 7);
        for (int i = 0; i < maximum.Length; i++)
            fragmented.Push(maximum.AsSpan(i, 1), TimeSpan.FromTicks(i));
        fragmented.Push(next, null);
        Require(output.Frames is [{ Length: 8184 }, { Value: 43 }] && output.Frames[0].Pts == TimeSpan.Zero &&
            output.Frames[1].Pts.Ticks == maximum.Length - 1, "Maximum frame or repeated PTS markers failed.");
    }

    private static void VerifyRecovery()
    {
        byte[] frame = Frame(42);
        var sink = new DecodedMediaPlayback();
        using var parser = new AdtsAacPlayback(sink);
        // One false header claims 8191 bytes. Another consumes the next frame's sync byte.
        parser.Push([7, 0xff, 0, 98, 0xff, 0xf1, 0x4c, 0x83, 0xff, 0xff, 0xfc,
            0xff, 0xf1, 0x4c, 0x80, 0x01, 0x3f, 0xfc, 41, .. frame[..3]], Start);
        parser.Push([.. frame[3..], .. Frame(43)], Later);
        Require(sink.Frames is [{ Value: 42 }, { Value: 43 }] && sink.Frames[0].Pts == Start &&
            sink.Frames[1].Pts == Later, "Lost ADTS sync or PES timing after joining mid-frame.");

        var tail = new DecodedMediaPlayback();
        using var ending = new AdtsAacPlayback(tail);
        ending.Push([7, 8, 9, .. frame], Start);
        Require(tail.Frames.Count == 0, "An unaligned header needs confirmation.");
        ending.Finish();
        ending.Finish();
        Require(tail.Frames is [{ Value: 42 }], "Lost or repeated the final complete frame.");

        // A spurious frame ends just before ff 00. Splitting the next header
        // must not make us decode the candidate or reject the real frames.
        byte[] joined = [.. Frame(41), 0xff, 0x00, .. frame, .. Frame(43)];
        for (int split = frame.Length; split <= joined.Length; split++)
        {
            var recovered = new DecodedMediaPlayback();
            using var joining = new AdtsAacPlayback(recovered);
            // At the exact frame boundary only a timestamped first frame
            // can be played immediately. An untimed candidate needs lookahead.
            bool timed = split != frame.Length;
            joining.Push(joined.AsSpan(0, split), timed ? Start : null);
            joining.Push(joined.AsSpan(split), timed ? null : Start);
            Require(recovered.Frames is [{ Value: 42 }, { Value: 43 }] && recovered.Frames[0].Pts == Start,
                $"A false ADTS candidate survived a split at {split}.");
        }

        for (int split = 1; split < 7; split++)
        {
            var truncated = new DecodedMediaPlayback();
            using var partial = new AdtsAacPlayback(truncated);
            partial.Push([.. frame, .. frame[..split]], Start);
            partial.Finish();
            Require(truncated.Frames is [{ Value: 42 }], "A truncated header lost or repeated the preceding frame.");
        }
    }

    private static void VerifyClock()
    {
        var sink = new DecodedMediaPlayback();
        using var parser = new AdtsAacPlayback(sink);
        byte[] mono = Frame(10, index: 4, channels: 1);
        parser.Push(mono, null);
        parser.Push(mono.AsSpan(0, 1), null);
        parser.Push(mono.AsSpan(1), Start);
        Require(sink.Frames.Count == 0, "Decoded a frame without a PTS.");
        const int count = 10_001;
        for (int i = 0; i < count; i++)
        {
            parser.Push(mono, null);
            var frame = sink.Frames[i];
            Require(frame is { Rate: 44_100, Channels: 1 } && frame.Pts.Ticks == Start.Ticks + Ticks(i, 44_100) &&
                frame.Duration == Ticks(i + 1, 44_100) - Ticks(i, 44_100), "44.1 kHz clock drift.");
        }
        parser.Push([.. Frame(11, index: 10), .. Frame(12)], null);
        var changed = sink.Frames[count];
        Require(changed is { Rate: 11_025, Channels: 2 } && changed.Pts.Ticks == Start.Ticks + Ticks(count, 44_100) &&
            changed.Duration == Ticks(1, 11_025) && sink.Frames[count + 1].Pts.Ticks == changed.Pts.Ticks + changed.Duration,
            "Fractional ticks from a previous sample rate leaked into the new clock.");
        parser.Push([.. mono, .. mono], Later);
        Require(sink.Frames[^2].Pts == Later && sink.Frames[^1].Pts.Ticks == Later.Ticks + Ticks(1, 44_100),
            "PES timestamp did not re-anchor the clock.");

        static long Ticks(int frames, int rate) => frames * 1024L * TimeSpan.TicksPerSecond / rate;
    }

    private static void VerifyInvalid()
    {
        // A first PES can be an accidental ADTS match. A second consecutive
        // header confirms the unsupported AAC profile or multi-block format.
        foreach (bool main in new[] { true, false })
        {
            byte[] unsupported = Frame(41);
            if (main) unsupported[2] = 0x0c;
            else unsupported[6] = 0xfd;
            int warnings = 0;
            using var file = new FileMediaAudioDecoder(new(), () => warnings++);
            file.Transport(0x0f, unsupported, Start);
            Require(warnings == 0, "An isolated sync candidate disabled file audio.");
            file.Transport(0x0f, unsupported, Later);
            file.Transport(0x0f, unsupported, Later);
            Require(warnings == 1, "Unsupported ADTS should report file audio unavailable once.");

            using var parser = new AdtsAacPlayback(new DecodedMediaPlayback());
            parser.Push(unsupported, Start);
            try { parser.Push(unsupported, Later); }
            catch (NotSupportedException) { continue; }
            throw new InvalidDataException("Silently skipped an unsupported ADTS stream.");
        }

        byte[] valid = Frame(42);
        foreach (var (index, value) in new (int, byte)[] {
            (0, 0), (1, 0xf3), (2, 0x0c), (2, 0x7c), (5, 0xff), (6, 0xfd) })
        {
            byte[] invalid = Frame(41);
            invalid[index] = value;
            if (index == 5) invalid[4] = 0; // size 7, no payload
            var sink = new DecodedMediaPlayback();
            using var parser = new AdtsAacPlayback(sink);
            parser.Push([.. invalid, .. valid, .. valid], Start);
            Require(sink.Frames is [{ Value: 42 }, { Value: 42 }], "Invalid initial header reached the decoder.");
            try { parser.Push(invalid, null); }
            catch (NotSupportedException) { continue; }
            throw new InvalidDataException("Invalid ADTS header after sync was accepted.");
        }
    }

    private static byte[] Frame(byte value, int index = 3, int channels = 2, bool crc = false, int payload = 1)
    {
        int header = crc ? 9 : 7;
        int length = header + payload;
        byte[] frame = new byte[length];
        frame[0] = 0xff;
        frame[1] = crc ? (byte)0xf0 : (byte)0xf1;
        frame[2] = (byte)(0x40 | index << 2);
        frame[3] = (byte)(channels << 6 | length >> 11);
        frame[4] = (byte)(length >> 3);
        frame[5] = (byte)(length << 5 | 31);
        frame[6] = 0xfc;
        frame.AsSpan(header).Fill(value);
        return frame;
    }

    private static void Require(bool valid, string message)
    {
        if (!valid) throw new InvalidDataException(message);
    }
}

// Link the actual parser and observe its raw decoder calls without native codecs or sockets.
namespace HaishinKit.Playback
{
    internal sealed class DecodedMediaPlayback : IDecodedAudioSink
    {
        public readonly List<(byte Value, int Length, int Rate, int Channels, TimeSpan Pts, long Duration)> Frames = [];
        public void ObserveDecoderAudio(TimeSpan time, ReadOnlySpan<short> samples, int rate, int channels) { }
        public void AddAudio(TimeSpan time, short[] pcm) => throw new NotSupportedException();
    }

    internal sealed class AacPlayback(IDecodedAudioSink playback) : IAacPlayback
    {
        private int channels;
        public int SampleRate { get; private set; }

        public void Configure(ReadOnlySpan<byte> asc)
        {
            if (asc.Length != 2 || asc[0] >> 3 != 2 || (asc[1] & 7) != 0) throw new InvalidDataException();
            SampleRate = HaishinKit.Codecs.AudioCodec.AacSampleRates[(asc[0] & 7) << 1 | asc[1] >> 7];
            channels = asc[1] >> 3 & 15;
        }

        public void DecodeAac(ReadOnlySpan<byte> data, TimeSpan pts, long? duration)
        {
            if (data.ContainsAnyExcept(data[0])) throw new InvalidDataException("Incorrect frame boundaries.");
            ((DecodedMediaPlayback)playback).Frames.Add((data[0], data.Length, SampleRate, channels, pts, duration ?? throw new InvalidDataException()));
        }

        public void EndSequence() => throw new InvalidOperationException("ADTS has no RTMP sequence boundaries.");
        public void Dispose() { }
    }
}
