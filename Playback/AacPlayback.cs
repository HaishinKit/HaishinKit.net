#if !WINDOWS
using HaishinKit.Codecs;

namespace HaishinKit.Playback;

// AAC packets are timed in the source clock. Playback always consumes stereo at 48 kHz.
internal sealed class AacPlayback(IDecodedAudioSink playback) : IDisposable
{
    private const int OutputRate = 48_000;
    private AudioCodec? decoder;
    private byte[] configuration = [];
    private TimeSpan? anchor;
    private long outputFrames;
    private int phase;
    private short lastLeft, lastRight;

    public int SampleRate => decoder!.SampleRate;

    public void Configure(ReadOnlySpan<byte> asc)
    {
        if (decoder is not null && asc.SequenceEqual(configuration))
            return;
        AudioCodec next;
        try { next = AudioCodec.CreateAacDecoder(asc); }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            throw new NotSupportedException(OperatingSystem.IsMacOS()
                ? "macOS AAC playback requires a matching libhkaac.dylib with decoder exports. Rebuild Codecs/Aac/native/build.sh and place it beside the application."
                : "Linux AAC playback requires libfdk-aac.so.2.", error);
        }
        if (next.PlaybackChannels != 2 || next.SampleRate is < 8_000 or > OutputRate)
        {
            next.Dispose();
            throw new NotSupportedException("AAC playback requires 8–48 kHz mono or stereo AAC-LC.");
        }
        decoder?.Dispose();
        decoder = next;
        configuration = asc.ToArray();
        anchor = null;
    }

    public void DecodeAac(ReadOnlySpan<byte> data, TimeSpan pts)
    {
        if (decoder is null || decoder.Decode(data, out var source, out int channels) is not { Length: > 0 } pcm)
            return;
        playback.ObserveDecoderAudio(pts, source, decoder.SampleRate, channels);

        // RTMP timestamps are quantized to milliseconds. Preserve a continuous sample
        // clock across rounding errors but respect real gaps and configuration changes.
        TimeSpan position = anchor.GetValueOrDefault() +
            TimeSpan.FromTicks((long)((Int128)outputFrames * TimeSpan.TicksPerSecond / OutputRate));
        if (!anchor.HasValue || (pts - position).Duration() > TimeSpan.FromMilliseconds(1.1))
        {
            position = pts;
            anchor = pts;
            outputFrames = phase = 0;
            lastLeft = pcm[0];
            lastRight = pcm[1];
        }
        short[] output = decoder.SampleRate == OutputRate ? pcm : Upsample(pcm);
        outputFrames += output.Length / 2;
        playback.AddAudio(position, output);
    }

    // Keep the fractional position and the previous stereo pair across packet boundaries.
    private short[] Upsample(short[] pcm)
    {
        int end = pcm.Length / 2 * OutputRate;
        int count = (end - phase + SampleRate - 1) / SampleRate;
        short[] result = new short[count * 2];
        for (int i = 0; i < result.Length; i += 2, phase += SampleRate)
        {
            int offset = phase / OutputRate * 2;
            int fraction = phase % OutputRate;
            short left = offset == 0 ? lastLeft : pcm[offset - 2];
            short right = offset == 0 ? lastRight : pcm[offset - 1];
            result[i] = Interpolate(left, pcm[offset], fraction);
            result[i + 1] = Interpolate(right, pcm[offset + 1], fraction);
        }
        phase -= end;
        lastLeft = pcm[^2];
        lastRight = pcm[^1];
        return result;

        static short Interpolate(short a, short b, int fraction) =>
            (short)((a * (OutputRate - fraction) + b * fraction) / OutputRate);
    }

    public void Dispose() => decoder?.Dispose();
}
#endif
