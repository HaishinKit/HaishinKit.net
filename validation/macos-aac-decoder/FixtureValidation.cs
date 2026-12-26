using HaishinKit.Codecs;

internal static class FixtureValidation
{
    internal static void Run(string path)
    {
        byte[] stream = File.ReadAllBytes(path);
        if (stream.Length < 7) throw new InvalidDataException("Missing ADTS fixture.");
        int index = (stream[2] >> 2) & 15, channels = ((stream[2] & 1) << 2) | (stream[3] >> 6);
        int[] rates = [96000, 88200, 64000, 48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000];
        if (index >= rates.Length || channels is not (1 or 2)) throw new InvalidDataException("Invalid fixture format.");
        byte[] asc = [(byte)(0x10 | (index >> 1)), (byte)((index << 7) | (channels << 3))];
        using var decoder = AudioCodec.CreateAacDecoder(asc);
        int offset = 0, packets = 0;
        var output = new List<short>();
        while (offset < stream.Length)
        {
            if (offset + 7 > stream.Length || stream[offset] != 0xff || (stream[offset + 1] & 0xf6) != 0xf0 ||
                (stream[offset + 2] >> 6) != 1 || ((stream[offset + 2] >> 2) & 15) != index ||
                (((stream[offset + 2] & 1) << 2) | (stream[offset + 3] >> 6)) != channels || (stream[offset + 6] & 3) != 0)
                throw new InvalidDataException("Unsupported fixture ADTS header.");
            int length = ((stream[offset + 3] & 3) << 11) | (stream[offset + 4] << 3) | (stream[offset + 5] >> 5);
            int header = (stream[offset + 1] & 1) != 0 ? 7 : 9;
            if (length <= header || offset + length > stream.Length) throw new InvalidDataException("Truncated fixture.");
            var playback = decoder.Decode(stream.AsSpan(offset + header, length - header), out var pcm, out int codedChannels);
            // Media Foundation may buffer the first access unit. Advance the input
            // without replaying it and count only complete decoded blocks below.
            if (offset == 0 && OperatingSystem.IsWindows() && rates[index] <= 48000 &&
                playback == null && pcm.IsEmpty)
            {
                offset += length;
                continue;
            }
            if (playback?.Length != 2048 || codedChannels != channels || pcm.Length != 1024 * channels)
                throw new InvalidDataException("Fixture decode returned incorrect PCM.");
            // Ignore encoder priming at the head, preserving continuous sample indices afterwards.
            if (packets >= 2) output.AddRange(pcm.ToArray());
            packets++;
            offset += length;
        }
        if (packets < 8 || decoder.SampleRate != rates[index]) throw new InvalidDataException("Missing decoded samples.");
        for (int c = 0; c < channels; c++)
        {
            double square = 0, real = 0, imaginary = 0, otherReal = 0, otherImaginary = 0;
            double target = 440 + c * 440, other = c == 0 ? 880 : 440;
            int samples = output.Count / channels;
            for (int i = 0; i < samples; i++)
            {
                double sample = output[i * channels + c];
                square += sample * sample;
                real += sample * Math.Cos(2 * Math.PI * target * i / rates[index]);
                imaginary += sample * Math.Sin(2 * Math.PI * target * i / rates[index]);
                otherReal += sample * Math.Cos(2 * Math.PI * other * i / rates[index]);
                otherImaginary += sample * Math.Sin(2 * Math.PI * other * i / rates[index]);
            }
            double rms = Math.Sqrt(square / samples);
            if (rms < 500 || real * real + imaginary * imaginary <= 4 * (otherReal * otherReal + otherImaginary * otherImaginary))
                throw new InvalidDataException($"Fixture channel {c} was silent or had the wrong tone.");
        }
        Console.WriteLine($"PASS FFmpeg AAC-LC fixture {rates[index]} Hz / {channels} channels; {packets} decoded blocks, RMS and 440/880 Hz channel identity");
    }
}
