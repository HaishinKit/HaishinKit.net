namespace HaishinKit.Mixer.Audio;

/// <summary>Converts consecutive 20 ms blocks of 48 kHz stereo PCM16 to an indexed AAC rate, mono or stereo.</summary>
/// <remarks>Use one converter per uninterrupted stream on a single thread. The 44.1 kHz path
/// starts with silent history and adds less than one millisecond of fixed filter delay.</remarks>
public sealed class MixerAudioBlockConverter
{
    private const int InputFrames = 960;
    private readonly int channels;
    private readonly short[] result;
    private readonly Pcm16RateConverter? resampler;
    private readonly short[] window;
    private readonly record struct Block(int Frames, int Center, int Phase);
    private readonly Block first, second;
    private bool alternate;

    public MixerAudioBlockConverter(MixerAudioFormat output)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (!Codecs.AudioCodec.AacSampleRates.Contains(output.SampleRate))
            throw new ArgumentOutOfRangeException(nameof(output), "Expected an indexed AAC rate from 8 to 96 kHz.");

        channels = output.Channels;
        if (output.SampleRate == 48_000)
        {
            result = channels == 1 ? new short[InputFrames] : [];
            window = [];
            return;
        }

        // All indexed AAC rates align every 40 ms. At 11,025 Hz alternate
        // 221 and 220 frames, keeping the fractional phase across the boundary.
        int rate = output.SampleRate;
        int a = (rate + 25) / 50, b = rate / 50;
        resampler = new Pcm16RateConverter(48_000, rate);
        var x = resampler.GetWindow(a + b, a);
        var y = resampler.GetWindow(a + b + a, b);
        long start = Math.Min(x.First, y.First - InputFrames);
        long end = Math.Max(x.First + x.Frames, y.First - InputFrames + y.Frames);
        first = new(a, (int)(x.First - start) + x.Center, x.Phase);
        second = new(b, (int)(y.First - InputFrames - start) + y.Center, y.Phase);
        window = new short[(end - start) * channels];
        result = new short[a * channels];
    }

    /// <summary>Consumes exactly 960 interleaved stereo frames. Read the returned span synchronously
    /// before changing the input or calling this method again.</summary>
    public ReadOnlySpan<short> Convert(ReadOnlySpan<short> stereo)
    {
        if (stereo.Length != InputFrames * 2)
            throw new ArgumentException("Expected 960 stereo frames.", nameof(stereo));
        if (resampler is null && channels == 2) return stereo;

        // Place the new block at the end of the window so the filter never needs future samples.
        int inputLength = InputFrames * channels;
        Span<short> block = resampler is null ? result : window.AsSpan(^inputLength);
        if (channels == 2) stereo.CopyTo(block);
        else
            for (int frame = 0; frame < InputFrames; frame++)
                block[frame] = (short)Math.Round((stereo[2 * frame] + stereo[2 * frame + 1]) * 0.5);

        if (resampler is not null)
        {
            var layout = alternate ? second : first;
            alternate = !alternate;
            var samples = result.AsSpan(0, layout.Frames * channels);
            resampler.Convert(window, channels, layout.Center, layout.Phase, samples);
            window.AsSpan(inputLength).CopyTo(window);
            return samples;
        }
        return result;
    }
}
