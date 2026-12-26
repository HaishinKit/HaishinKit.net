using System.Reflection;
using HaishinKit.Codecs;
using HaishinKit.Streaming;

// Exercise the portable playback path with a real observer, without a network session.
internal sealed class AacPlaybackCheck : IStreamPlaybackObserver
{
    private const int OutputRate = 48_000;
    private readonly short[] source = new short[2048], output = new short[2048 * (OutputRate / 8000)];
    private int sourceCount, outputCount, sourceLength, outputLength;
    private TimeSpan sourcePts, outputPts;
    private PlaybackPcmFormat sourceFormat, outputFormat;

    public void OnVideoFrame(TimeSpan pts) { }

    public void OnDecoderAudioBuffer(TimeSpan pts, ReadOnlySpan<short> samples, PlaybackPcmFormat format)
    {
        samples.CopyTo(source);
        (sourcePts, sourceFormat, sourceLength) = (pts, format, samples.Length);
        sourceCount++;
    }

    public void OnAudioBuffer(TimeSpan pts, ReadOnlySpan<short> samples, int rate, int channels)
    {
        samples.CopyTo(output);
        (outputPts, outputFormat, outputLength) = (pts, new PlaybackPcmFormat(rate, channels), samples.Length);
        outputCount++;
    }

    internal static void Run(ReadOnlySpan<byte> asc, ReadOnlySpan<byte> packet, int rate, int channels)
    {
        var assembly = typeof(AudioCodec).Assembly;
        var sinkType = assembly.GetType("HaishinKit.Playback.DecodedMediaPlayback", true)!;
        var sink = Activator.CreateInstance(sinkType, [OutputRate, 2, TimeProvider.System])!;
        var observer = new AacPlaybackCheck();
        sinkType.GetProperty("Observer", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(sink, observer);
        var type = assembly.GetType("HaishinKit.Playback.AacPlayback", true)!;
        using var playback = (IDisposable)Activator.CreateInstance(type, [sink])!;
        var configure = type.GetMethod("Configure")!.CreateDelegate<Action<ReadOnlySpan<byte>>>(playback);
        var decode = type.GetMethod("DecodeAac")!.CreateDelegate<Action<ReadOnlySpan<byte>, TimeSpan, long?>>(playback);
        configure(asc);
        using var reference = AudioCodec.CreateAacDecoder(asc);

        // Prefix the public stereo block with its preceding pair. Compute every
        // expected sample from the absolute frame number, including packet seams.
        var stereo = new short[2050];
        // Warm the playback queue past its largest window (3.84 s at 48 kHz).
        const int warmup = 192, packets = warmup + 64;
        long allocated = 0, payload = 0;
        for (int i = 0; i < packets; i++)
        {
            // A gap resets interpolation history without resetting the decoder.
            int block = i < 13 ? i : i - 13;
            var start = i < 13 ? TimeSpan.Zero : TimeSpan.FromSeconds(2);
            var pts = start + TimeSpan.FromMilliseconds(block * 1024 * 1000 / rate);
            var pcm = reference.Decode(packet, out var coded, out _) ?? throw new InvalidDataException("No AAC reference.");
            (block == 0 ? pcm.AsSpan(0, 2) : stereo.AsSpan(2048)).CopyTo(stereo);
            pcm.CopyTo(stereo, 2);
            long first = Frames(block), end = Frames(block + 1);
            long before = GC.GetAllocatedBytesForCurrentThread();
            decode(packet, pts, null);
            if (i >= warmup)
            {
                allocated += GC.GetAllocatedBytesForCurrentThread() - before;
                payload += (end - first) * 2 * sizeof(short);
            }
            if (observer.sourceCount != i + 1 || observer.sourcePts != pts ||
                observer.sourceFormat != new PlaybackPcmFormat(rate, channels) ||
                !coded.SequenceEqual(observer.source.AsSpan(0, observer.sourceLength)) ||
                observer.outputCount != i + 1 || observer.outputLength != (end - first) * 2 ||
                observer.outputFormat != new PlaybackPcmFormat(OutputRate, 2) ||
                observer.outputPts != start + TimeSpan.FromTicks(first * TimeSpan.TicksPerSecond / OutputRate))
                throw new InvalidDataException($"Incorrect AAC observation or timing at {rate} Hz / {channels} ch, packet {i}.");
            for (int n = 0; n < observer.outputLength; n++)
            {
                long position = (first + n / 2) * rate - block * 1024L * OutputRate;
                int index = (int)(position / OutputRate) * 2 + n % 2;
                int fraction = (int)(position % OutputRate);
                int sample = rate == OutputRate ? pcm[n] :
                    (stereo[index] * (OutputRate - fraction) + stereo[index + 2] * fraction) / OutputRate;
                if (observer.output[n] != sample)
                    throw new InvalidDataException($"Incorrect AAC sample at {rate} Hz / {channels} ch, packet {i}, sample {n}.");
            }
        }
        decode([], TimeSpan.Zero, null);
        if (observer.sourceCount != packets || observer.outputCount != packets)
            throw new InvalidDataException("Empty AAC packet exposed stale playback PCM.");
        // One owned output array per packet, plus its header and alignment.
        if (allocated > payload + (packets - warmup) * 128)
            throw new InvalidDataException($"Excess AAC playback allocation at {rate} Hz / {channels} ch: {allocated - payload} bytes.");
        Console.WriteLine($"PASS AAC playback {rate} Hz / {channels} ch, PCM, PTS, {allocated / (packets - warmup)} managed bytes per packet.");
        if (rate is 44100 or 48000) AacPcmReuseCheck.Run(reference, asc, packet, channels);

        long Frames(int blocks) => (blocks * 1024L * OutputRate + rate - 1) / rate;
    }
}
