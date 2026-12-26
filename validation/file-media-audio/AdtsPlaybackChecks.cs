using HaishinKit.Playback;

// Opt in with a one-second tone. Exercise the platform decoder through the same
// public payload API a host uses when scheduling an MPEG-TS file.
internal static class AdtsPlaybackChecks
{
    private const int SamplesPerSecond = 48_000 * 2;
    private const int LeadIn = SamplesPerSecond / 10;

    public static void Run(string path)
    {
        byte[] data = File.ReadAllBytes(path);
        short[] reference = Decode(data, fragmented: false);
        short[] split = Decode(data, fragmented: true);
        if (reference.AsSpan(0, LeadIn).ContainsAnyExcept((short)0) ||
            split.AsSpan(0, LeadIn).ContainsAnyExcept((short)0))
            throw new InvalidDataException("PCM arrived before the first ADTS timestamp.");

        // The fixture has audible signal on both output channels throughout
        // its middle 800 ms. Allow small native decoder rounding differences.
        long energy = 0, difference = 0;
        for (int i = 0; i < reference.Length; i++)
        {
            energy += Math.Abs((int)reference[i]);
            difference += Math.Abs(reference[i] - split[i]);
        }
        for (int tenth = 1; tenth < 9; tenth++)
        for (int channel = 0; channel < 2; channel++)
        {
            int start = LeadIn + tenth * SamplesPerSecond / 10;
            int peak = 0;
            for (int i = start + channel; i < start + SamplesPerSecond / 10; i += 2)
                peak = Math.Max(peak, Math.Abs((int)reference[i]));
            if (peak < 256) throw new InvalidDataException($"No tone at {tenth * 100} ms, channel {channel}.");
        }
        if (difference * 100 > energy)
            throw new InvalidDataException($"Fragmentation changed the decoded audio (absolute error {difference}/{energy}).");
        Console.WriteLine($"PASS: ADTS resynchronization, fragmented payloads and timed stereo PCM ({Path.GetFileName(path)})");
    }

    private static short[] Decode(ReadOnlySpan<byte> data, bool fragmented)
    {
        var output = new FileMediaAudioBuffer(retainedSamples: 2 * SamplesPerSecond);
        using var decoder = new FileMediaAudioDecoder(output,
            () => throw new InvalidDataException("AAC unavailable. Check the fixture and native decoder."));
        TimeSpan pts = TimeSpan.FromSeconds(3);
        if (fragmented)
        {
            // Join in the tail of an earlier packet, then split a sync word,
            // headers and payloads across calls. Only the first part carries PTS.
            decoder.Transport(0x0f, [0x21, 0xff, 0x00, 0x34], null);
            decoder.Transport(0x0f, data[..1], pts);
            data = data[1..];
            while (!data.IsEmpty)
            {
                int size = Math.Min(37, data.Length);
                decoder.Transport(0x0f, data[..size], null);
                data = data[size..];
            }
        }
        else decoder.Transport(0x0f, data, pts);

        // Present() subtracts 40 ms. Begin mixing 100 ms before the source PTS.
        output.Present(pts - TimeSpan.FromMilliseconds(60));
        short[] samples = new short[LeadIn + SamplesPerSecond + LeadIn];
        output.Mix(samples, 100);
        return samples;
    }
}
