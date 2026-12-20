namespace HaishinKit.Mixer.Audio;

/// <summary>Windowed-sinc conversion on an absolute sample timeline.</summary>
internal sealed class Pcm16RateConverter
{
    private const int BaseTapCount = 32;
    private const int PhaseCount = 128;
    private readonly int inputRate;
    private readonly int outputRate;
    private readonly int tapCount;
    private readonly int history;
    private readonly float[] coefficients;

    public Pcm16RateConverter(int inputRate, int outputRate)
    {
        this.inputRate = inputRate;
        this.outputRate = outputRate;
        // Keep the window width in time relative to the target Nyquist frequency.
        // With the supported rates this is bounded to 768 taps at 192 → 8 kHz.
        double rateRatio = Math.Max(1, (double)inputRate / outputRate);
        tapCount = 2 * (int)Math.Ceiling(BaseTapCount / 2 * rateRatio);
        history = tapCount / 2 - 1;
        coefficients = new float[tapCount * PhaseCount];
        double cutoff = 0.94 * Math.Min(1, (double)outputRate / inputRate);
        for (int phase = 0; phase < PhaseCount; phase++)
        {
            Span<float> row = coefficients.AsSpan(phase * tapCount, tapCount);
            double sum = 0;
            for (int tap = 0; tap < tapCount; tap++)
            {
                double x = tap - history - (double)phase / PhaseCount;
                double sinc = x == 0 ? cutoff : Math.Sin(Math.PI * x * cutoff) / (Math.PI * x);
                double window = 0.5 - 0.5 * Math.Cos(Math.Tau * (tap + 0.5) / tapCount);
                double weight = sinc * window;
                row[tap] = (float)weight;
                sum += weight;
            }
            for (int tap = 0; tap < tapCount; tap++)
                row[tap] /= (float)sum;
        }
    }

    public (long First, int Frames, int Center, int Phase) GetWindow(long firstSample, int frames)
    {
        Int128 first = (Int128)firstSample * inputRate;
        long center = checked((long)(first / outputRate));
        long start = Math.Max(0, center - history);
        Int128 last = ((Int128)firstSample + frames - 1) * inputRate;
        long end = checked((long)(last / outputRate) + tapCount - history);
        return (start, checked((int)(end - start)), (int)(center - start), (int)(first % outputRate));
    }

    public void Convert(ReadOnlySpan<short> source, int channels, int center, int phase, Span<short> destination)
    {
        for (int frame = 0; frame < destination.Length; frame += channels)
        {
            int tableOffset = phase * PhaseCount / outputRate * tapCount;
            var row = coefficients.AsSpan(tableOffset, tapCount);
            for (int channel = 0; channel < channels; channel++)
            {
                double sample = 0;
                for (int tap = 0; tap < tapCount; tap++)
                {
                    int inputFrame = Math.Max(0, center - history + tap);
                    sample += source[inputFrame * channels + channel] * (double)row[tap];
                }
                destination[frame + channel] = (short)Math.Clamp(Math.Round(sample), short.MinValue, short.MaxValue);
            }
            phase += inputRate;
            center += phase / outputRate;
            phase %= outputRate;
        }
    }
}
