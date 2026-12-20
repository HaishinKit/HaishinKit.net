using HaishinKit.Mixer.Audio;

var stereo = new short[960 * 2];
try
{
    _ = new MixerAudioBlockConverter(new(32_001, 1));
    throw new IOException("Accepted an unsupported rate.");
}
catch (ArgumentOutOfRangeException) { }

foreach (int rate in new[] { 48_000, 44_100 })
foreach (int channels in new[] { 1, 2 })
{
    var converter = new MixerAudioBlockConverter(new(rate, channels));
    try
    {
        converter.Convert(stereo.AsSpan(2));
        throw new IOException("Accepted a short block.");
    }
    catch (ArgumentException) { }

    // Frequencies deliberately span a nonintegral number of cycles per block.
    double maxError = 0;
    for (int block = 0; block < 100; block++)
    {
        for (int i = 0; i < 960; i++)
        {
            double time = (block * 960 + i) / 48_000d;
            stereo[i * 2] = (short)Math.Round(Tone(997, time));
            stereo[i * 2 + 1] = (short)Math.Round(Tone(499, time));
        }
        var samples = converter.Convert(stereo);
        if (samples.Length != rate / 50 * channels)
            throw new IOException("Wrong output length.");
        if (rate == 48_000 && channels == 2 && !samples.SequenceEqual(stereo))
            throw new IOException("Passthrough changed the source.");

        for (int i = block == 0 ? 48 : 0; i < rate / 50; i++)
        {
            double time = (block * (rate / 50) + i) / (double)rate - (rate == 44_100 ? 17 / 48_000d : 0);
            double left = Tone(997, time), right = Tone(499, time);
            maxError = Math.Max(maxError, Math.Abs(samples[i * channels] - (channels == 1 ? (left + right) / 2 : left)));
            if (channels == 2)
                maxError = Math.Max(maxError, Math.Abs(samples[i * 2 + 1] - right));
        }
    }
    if (maxError > 24) throw new IOException($"Level, channel or continuity error: {maxError}");

    Array.Fill(stereo, short.MinValue);
    converter.Convert(stereo);
    if (converter.Convert(stereo).ContainsAnyExcept(short.MinValue))
        throw new IOException("Full-scale input overflow or DC gain error.");

    long before = GC.GetAllocatedBytesForCurrentThread();
    long frames = 0;
    for (int i = 0; i < 3_000; i++) frames += converter.Convert(stereo).Length / channels;
    if (GC.GetAllocatedBytesForCurrentThread() != before || frames != 60L * rate)
        throw new IOException("Allocated or drifted in a minute of audio.");
    Console.WriteLine($"PASS {rate} Hz, {channels} ch, peak tone error {maxError:F2}, no allocations or drift");
}

foreach (int rate in HaishinKit.Codecs.AudioCodec.AacSampleRates)
foreach (int channels in new[] { 1, 2 })
{
    var converter = new MixerAudioBlockConverter(new(rate, channels));
    long frames = 0;
    // 500 Hz is periodic over 20 ms. Compare a full two-block period including the 11025 Hz phase.
    for (int i = 0; i < 960; i++)
        stereo[2 * i] = stereo[2 * i + 1] = (short)Math.Round(Tone(500, i / 48_000d));
    short[][] reference = [[], []];
    for (int i = 0; i < 100; i++)
    {
        var output = converter.Convert(stereo);
        frames += output.Length / channels;
        if (frames != ((i + 1) * rate + 25) / 50) throw new IOException($"Drift at {rate} Hz.");
        if (i is 2 or 3) reference[i % 2] = output.ToArray();
        if (i >= 4 && !output.SequenceEqual(reference[i % 2])) throw new IOException($"Phase error at {rate} Hz.");
        if (i > 1 && Math.Abs(output[0] - output[^1]) > 12_000) throw new IOException("Unexpected discontinuity.");
    }
}
Console.WriteLine("PASS: all indexed AAC rates, two-second mono/stereo conversion.");

var mono = new MixerAudioBlockConverter(new(44_100, 1));
for (int i = 0; i < 960; i++)
    stereo[2 * i] = stereo[2 * i + 1] = (short)Math.Round(Tone(23_500, i / 48_000d));
mono.Convert(stereo);
double energy = 0;
foreach (double sample in mono.Convert(stereo)) energy += sample * sample;
double alias = Math.Sqrt(energy / 882) / (12_000 / Math.Sqrt(2));
if (alias > 0.02) throw new IOException($"Out-of-band energy folded into the output: {alias}");
Console.WriteLine($"PASS 23.5 kHz attenuation {-20 * Math.Log10(alias):F1} dB");

static double Tone(int hz, double seconds) => 12_000 * Math.Sin(Math.Tau * hz * seconds);
