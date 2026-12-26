using System.Buffers.Binary;
using System.Reflection;
using HaishinKit.Codecs;
using HaishinKit.Codecs.Opus;
using HaishinKit.Mixer.Screens;
using HaishinKit.Streaming;
using HaishinKit.Streaming.Rtmp;

// Feed identical encoded audio twice. The second start is within the normal
// timestamp rounding tolerance, so only SequenceEnd can break the sample clock.
internal sealed class AacSequenceCheck : IStreamPlaybackObserver
{
    private const int Rate = 44_100;
    private readonly record struct Block(TimeSpan Pts, PlaybackPcmFormat Format, short[] Samples);
    private readonly List<Block> source = [], output = [];

    public void OnVideoFrame(TimeSpan pts) { }
    public void OnDecoderAudioBuffer(TimeSpan pts, ReadOnlySpan<short> samples, PlaybackPcmFormat format) =>
        source.Add(new(pts, format, samples.ToArray()));
    public void OnAudioBuffer(TimeSpan pts, ReadOnlySpan<short> samples, int rate, int channels) =>
        output.Add(new(pts, new(rate, channels), samples.ToArray()));

    internal static void Run()
    {
        using var encoder = AudioCodec.CreateEncoder(AudioStreamCodec.AacRaw, new(Rate, 2, 128_000));
        byte[] header = [0x90, .. "mp4a"u8, .. encoder.GetStreamFormat().DecoderConfiguration.Span];
        byte[] end = [0x92, .. "mp4a"u8];
        var packets = new byte[20][];
        var pcm = new short[1024 * 2];
        for (int i = 0; i < packets.Length; i++)
        {
            for (int j = 0; j < 1024; j++)
                pcm[2 * j] = pcm[2 * j + 1] = (short)(8000 * Math.Sin(2 * Math.PI * 440 * (1024 * i + j) / Rate));
            packets[i] = [0x91, .. "mp4a"u8, .. encoder.Encode(pcm)];
        }

        const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        var sink = typeof(AudioCodec).Assembly.GetType("HaishinKit.Playback.DecodedMediaPlayback", true)!;
        var playback = Activator.CreateInstance(sink, [48_000, 2, new FixedTime()])!;
        var observer = new AacSequenceCheck();
        sink.GetProperty("Observer", Hidden)!.SetValue(playback, observer);
        var read = sink.GetMethod("ReadAudio")!.CreateDelegate<Func<long, int, bool, ScreenAudioFrame?>>(playback);
        var picture = new ScreenFrame(new byte[6], 2, 2);
        sink.GetMethod("AddVideo")!.Invoke(playback, [TimeSpan.Zero, TimeSpan.FromSeconds(2), picture, null]);
        var type = typeof(RtmpInput).Assembly.GetType("HaishinKit.Streaming.Rtmp.RtmpMediaDecoder", true)!;
        using var receiver = (IDisposable)Activator.CreateInstance(type, [playback, null, null, false, false])!;
        var decode = type.GetMethod("Decode", Hidden)!.CreateDelegate<Action<byte, uint, Span<byte>>>(receiver);

        void Sequence(uint start, bool repeat)
        {
            decode(8, 0, header);
            for (int i = 0; i < packets.Length; i++)
            {
                if (repeat && i == 10)
                {
                    decode(8, 0, header);
                    decode(8, 0, [0x90, .. "mp4a"u8]);
                }
                decode(8, start + (uint)(i * 1024 * 1000 / Rate), packets[i]);
            }
        }

        const uint Start = 4000;
        uint interval = (uint)(packets.Length * 1024 * 1000 / Rate);
        decode(8, 0, end);
        Sequence(Start, repeat: false);
        var raw = observer.source.ToArray();
        var converted = observer.output.ToArray();
        if (raw.Length == 0 || converted.Length == 0 ||
            raw.Any(b => b.Format != new PlaybackPcmFormat(Rate, 2)) ||
            converted.Any(b => b.Format != new PlaybackPcmFormat(48_000, 2)) ||
            !converted.Any(b => b.Samples.Any(s => Math.Abs((int)s) > 512)))
            throw new IOException("Missing audible 44.1 kHz AAC or 48 kHz stereo playback.");

        using var opus = new OpusEncoder();
        byte[] opusHeader = [0x90, .. "Opus"u8, .. opus.GetStreamFormat().DecoderConfiguration.Span];
        try { decode(8, 0, opusHeader); throw new IOException("Switched to Opus without SequenceEnd."); }
        catch (NotSupportedException) { }
        decode(8, 0, end);
        decode(8, 0, end);
        decode(8, 0, [0x90, .. "mp4a"u8]);
        decode(8, Start + interval, packets[0]);
        if (observer.source.Count != raw.Length || observer.output.Count != converted.Length)
            throw new IOException("Decoded AAC without a new AudioSpecificConfig.");
        if (read(0, 480, false) is null ||
            !ReferenceEquals(sink.GetMethod("ReadVideo", Type.EmptyTypes)!.Invoke(playback, null), picture))
            throw new IOException("Lost queued audio or video on AAC SequenceEnd.");

        void Restart(uint shift)
        {
            observer.source.Clear();
            observer.output.Clear();
            Sequence(Start + shift, repeat: true);
            Compare(converted, observer.output, TimeSpan.FromMilliseconds(shift));
            Compare(raw, observer.source, TimeSpan.FromMilliseconds(shift));
        }
        Restart(interval);
        // The observer sees source timestamps even if the playout origin was
        // accidentally reset. Check the mixer can still reach the second tone.
        int frames = (int)interval * 48;
        if (read(480, frames + 14_400, false) is not { } queued ||
            !queued.Samples.Span[(frames * 2)..].ContainsAnyExcept((short)0))
            throw new IOException("AAC restart changed the session clock or lost the second tone.");
        decode(8, 0, end);
        decode(8, 0, opusHeader);
        try { decode(8, 0, header); throw new IOException("Switched to AAC without SequenceEnd."); }
        catch (NotSupportedException) { }
        decode(8, Start + 2 * interval, [0x91, .. "Opus"u8, .. opus.Encode(new short[1920])]);
        if (observer.source[^1].Format.SampleRate != 48_000)
            throw new IOException("Opus failed after AAC SequenceEnd.");
        decode(8, 0, [0x92, .. "Opus"u8]);
        Restart(2 * interval + 20);
        Console.WriteLine($"PASS: AAC SequenceEnd, same ASC, repeated headers and Opus switch, {raw.Length} decoded blocks, {converted.Sum(b => b.Samples.Length / 2)} stereo frames at 48 kHz.");
        decode(8, 0, end);
        observer.CheckOpus(decode);
    }

    private void CheckOpus(Action<byte, uint, Span<byte>> decode)
    {
        using var encoder = new OpusEncoder();
        byte[] head = encoder.GetStreamFormat().DecoderConfiguration.ToArray();
        // Skip the entire first packet and the first 2.5 ms of the second.
        BinaryPrimitives.WriteUInt16LittleEndian(head.AsSpan(10), OpusEncoder.FrameSamples + 120);
        var packets = new byte[3][];
        var samples = new short[OpusEncoder.FrameSamples * 2];
        for (int i = 0; i < samples.Length; i++)
            samples[i] = (short)(8000 * Math.Sin(2 * Math.PI * (i % 2 == 0 ? 400 : 600) * (i / 2) / 48000));
        for (int i = 0; i < packets.Length; i++)
            packets[i] = encoder.Encode(samples);

        // Change the configuration in place, then restart with the same configuration.
        uint start = 6000;
        foreach (int gainDb in new[] { 20, -20, -20 })
        {
            source.Clear();
            output.Clear();
            BinaryPrimitives.WriteInt16LittleEndian(head.AsSpan(16), (short)(gainDb * 256));
            byte[] header = [0x90, .. "Opus"u8, .. head];
            using var reference = AudioCodec.CreateDecoder(AudioStreamCodec.Opus);
            for (int i = 0; i < packets.Length; i++)
            {
                // Identical headers must not reset the decoder or the remaining pre-skip.
                decode(8, 0, header);
                uint ms = start + (uint)i * 20;
                decode(8, ms, [0x97, 2, 0, 1, 44, 1, .. "Opus"u8, .. packets[i]]);
                var pts = TimeSpan.FromMilliseconds(ms) + TimeSpan.FromTicks(3); // 300 ns ModEx
                var pcm = reference.Decode(packets[i], out var coded, out int channels)!;
                if (source.Count != i + 1 || source[i].Pts != pts || source[i].Format != new PlaybackPcmFormat(48000, channels) ||
                    !source[i].Samples.AsSpan().SequenceEqual(coded) || output.Count != i)
                    throw new IOException("Incorrect Opus decoder observation or pre-skip across packets.");
                if (i == 0) continue;
                int skip = i == 1 ? 120 : 0;
                var block = output[i - 1];
                if (block.Pts != pts + TimeSpan.FromTicks(skip * TimeSpan.TicksPerSecond / 48000) ||
                    block.Format != new PlaybackPcmFormat(48000, 2) || block.Samples.Length != pcm.Length - skip * 2)
                    throw new IOException("Incorrect Opus playout timestamp or trimmed block size.");
                float gain = gainDb > 0 ? 10f : 0.1f;
                for (int j = 0; j < block.Samples.Length; j++)
                    if (block.Samples[j] != Math.Clamp(MathF.Round(pcm[skip * 2 + j] * gain), short.MinValue, short.MaxValue))
                        throw new IOException("Incorrect Opus gain or saturation.");
            }
            if (gainDb < 0) decode(8, 0, [0x92, .. "Opus"u8]);
            start += 60;
        }
        Console.WriteLine("PASS: Opus pre-skip across packets, raw PCM, signed gain, ModEx, repeated headers, reconfiguration and restart.");
    }

    private static void Compare(Block[] expected, List<Block> actual, TimeSpan shift)
    {
        if (actual.Count != expected.Length) throw new IOException("Unexpected block count after AAC restart.");
        for (int i = 0; i < expected.Length; i++)
        {
            var first = expected[i];
            var next = actual[i];
            if (next.Pts != first.Pts + shift || next.Format != first.Format || !next.Samples.AsSpan().SequenceEqual(first.Samples))
                throw new IOException($"AAC restart differs at block {i}, {first.Format.SampleRate} Hz: expected {first.Pts + shift} / {first.Samples.Length}, got {next.Pts} / {next.Samples.Length}.");
        }
    }

    private sealed class FixedTime : TimeProvider { public override long GetTimestamp() => 0; }
}
