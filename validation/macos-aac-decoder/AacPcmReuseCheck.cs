using HaishinKit.Codecs;

internal static class AacPcmReuseCheck
{
    internal static void Run(AudioCodec decoder, ReadOnlySpan<byte> asc, ReadOnlySpan<byte> packet, int channels)
    {
        using var other = AudioCodec.CreateAacDecoder(asc);
        var retained = decoder.Decode(packet, out var coded, out _) ?? throw new InvalidDataException("Missing AAC playback PCM.");
        if (other.Decode(packet, out var independent, out _) == null || coded.Overlaps(independent))
            throw new InvalidDataException("AAC decoders shared coded PCM.");
        retained[0] = 12345;

        const int frames = 64;
        var outputs = new short[frames][];
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < frames; i++)
        {
            var playback = decoder.Decode(packet, out var samples, out int count);
            if (playback?.Length != 2048 || count != channels || samples.Length != 1024 * channels ||
                samples.Overlaps(playback) != (channels == 2))
                throw new InvalidDataException("Incorrect AAC PCM layout or ownership.");
            outputs[i] = playback;
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        // One caller-owned short[2048] per packet, with room for the array header and alignment.
        if (allocated > frames * (2048 * sizeof(short) + 128))
            throw new InvalidDataException($"AAC {channels} ch allocated {allocated / frames} managed bytes per packet.");
        if (decoder.Decode([], out var empty, out _) != null || !empty.IsEmpty)
            throw new InvalidDataException("Empty AAC packet exposed stale PCM.");
        decoder.Reset();
        if (retained[0] != 12345 || outputs.Contains(retained) || outputs.Distinct().Count() != frames)
            throw new InvalidDataException("AAC decoder reused caller-owned PCM.");
        Console.WriteLine($"PASS AAC {decoder.SampleRate} Hz / {channels} ch PCM ownership, {allocated / frames} managed bytes per packet");
    }
}
