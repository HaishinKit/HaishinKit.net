namespace HaishinKit.Codecs.Aac;

// Raw 1024-sample AAC-LC access units share the same ASC and PCM contract on every platform.
internal static class AacLc
{
    internal static ReadOnlySpan<int> SampleRates =>
        [96000, 88200, 64000, 48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000];

    internal static (int SampleRate, int Channels) Parse(ReadOnlySpan<byte> asc)
    {
        if (asc.Length < 2)
            throw new InvalidDataException("AAC requires an AudioSpecificConfig.");
        int index = ((asc[0] & 7) << 1) | (asc[1] >> 7);
        int channels = (asc[1] >> 3) & 15;
        // Accept an optional sync extension explicitly disabling SBR and zero padding.
        var suffix = asc[2..];
        if (suffix is [0x56, 0xe5, 0x00, ..])
            suffix = suffix[3..];
        if ((asc[0] >> 3) != 2 || (asc[1] & 7) != 0 || index >= SampleRates.Length ||
            channels is not (1 or 2) || suffix.ContainsAnyExcept((byte)0))
            throw new NotSupportedException("Expected 1024-sample mono or stereo AAC-LC without SBR.");
        return (SampleRates[index], channels);
    }

    internal static short[] Playback(short[] pcm, int channels)
    {
        if (channels == 2) return pcm;
        short[] stereo = new short[pcm.Length * 2];
        for (int i = 0; i < pcm.Length; i++)
            stereo[2 * i] = stereo[2 * i + 1] = pcm[i];
        return stereo;
    }
}
