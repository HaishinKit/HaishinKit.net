#if !WINDOWS
using HaishinKit.Codecs;

namespace HaishinKit.Playback;

// AAC packets are timed in the source clock. Playback always consumes stereo at 48 kHz.
internal sealed class AacPlayback(IDecodedAudioSink playback) : IAacPlayback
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
        EndSequence();
        decoder = next;
        configuration = asc.ToArray();
    }

    public void EndSequence()
    {
        decoder?.Dispose();
        decoder = null;
        configuration = [];
        anchor = null;
        outputFrames = phase = 0;
        lastLeft = lastRight = 0;
    }

    // Media Foundation needs the source duration. Here the decoded PCM determines it.
    public void DecodeAac(ReadOnlySpan<byte> data, TimeSpan pts, long? duration)
    {
        if (decoder is null) return;
        ReadOnlySpan<short> pcm;
        int stride;
        short[]? direct = null;
        if (decoder.SampleRate < OutputRate && decoder.BufferedAacDecoder is { } buffered)
        {
            pcm = buffered.DecodeBorrowed(data, out stride);
            if (pcm.IsEmpty) return;
            playback.ObserveDecoderAudio(pts, pcm, decoder.SampleRate, stride);
        }
        else
        {
            // At 48 kHz the sink takes ownership. Older providers may also
            // return stereo playback PCM distinct from the observed channels.
            if (decoder.Decode(data, out var source, out int channels) is not { Length: > 0 } stereo)
                return;
            playback.ObserveDecoderAudio(pts, source, decoder.SampleRate, channels);
            pcm = stereo;
            stride = 2;
            if (decoder.SampleRate == OutputRate) direct = stereo;
        }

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
            lastRight = pcm[stride - 1];
        }
        short[] output = direct ?? Upsample(pcm, stride);
        outputFrames += output.Length / 2;
        playback.AddAudio(position, output);
    }

    // Keep the fractional position and the previous stereo pair across packet boundaries.
    private short[] Upsample(ReadOnlySpan<short> pcm, int stride)
    {
        int rate = SampleRate;
        int end = pcm.Length / stride * OutputRate;
        int count = (end - phase + rate - 1) / rate;
        short[] result = new short[count * 2];
        for (int i = 0; i < result.Length; i += 2, phase += rate)
        {
            int offset = phase / OutputRate * stride;
            int fraction = phase % OutputRate;
            short left = offset == 0 ? lastLeft : pcm[offset - stride];
            result[i] = Interpolate(left, pcm[offset], fraction);
            result[i + 1] = stride == 1 ? result[i]
                : Interpolate(offset == 0 ? lastRight : pcm[offset - 1], pcm[offset + 1], fraction);
        }
        phase -= end;
        lastLeft = pcm[^stride];
        lastRight = pcm[^1];
        return result;

        static short Interpolate(short a, short b, int fraction) =>
            (short)((a * (OutputRate - fraction) + b * fraction) / OutputRate);
    }

    public void Dispose() => EndSequence();
}
#endif
