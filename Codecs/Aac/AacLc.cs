namespace HaishinKit.Codecs.Aac;

// Native AAC-LC decoders can lend the original mono/stereo block to the
// resampler until the next decode, reset or disposal. Never queue this buffer.
internal interface IBorrowedAacDecoder
{
    ReadOnlySpan<short> DecodeBorrowed(ReadOnlySpan<byte> packet, out int channels);
}

internal static class AacLc
{
    private static ReadOnlySpan<int> IndexedSampleRates =>
        [96000, 88200, 64000, 48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000, 7350];

    // Index 12 is valid for Windows stream/file playback but outside the raw codec API.
    internal static ReadOnlySpan<int> SampleRates => IndexedSampleRates[..^1];

    private static (int Index, int Channels) ReadLayout(ReadOnlySpan<byte> asc) =>
        (((asc[0] & 7) << 1) | (asc[1] >> 7), (asc[1] >> 3) & 15);

    // Raw 1024-sample AAC-LC access units share the same ASC contract on every platform.
    internal static (int SampleRate, int Channels) Parse(ReadOnlySpan<byte> asc)
    {
        if (asc.Length < 2)
            throw new InvalidDataException("AAC requires an AudioSpecificConfig.");
        var (index, channels) = ReadLayout(asc);
        // Accept an optional sync extension explicitly disabling SBR and zero padding.
        var suffix = asc[2..];
        if (suffix is [0x56, 0xe5, 0x00, ..])
            suffix = suffix[3..];
        if ((asc[0] >> 3) != 2 || (asc[1] & 7) != 0 || index >= SampleRates.Length ||
            channels is not (1 or 2) || suffix.ContainsAnyExcept((byte)0))
            throw new NotSupportedException("Expected 1024-sample mono or stereo AAC-LC without SBR.");
        return (SampleRates[index], channels);
    }

#if WINDOWS
    private const int FirstPlaybackIndex = 3; // 48 kHz

    // RTMP, ADTS and file inputs check the AAC-LC header before configuration.
    // Media Foundation receives a fresh two-byte ASC, ignoring flags and suffixes.
    internal static (int SampleRate, int Channels) ParseWindowsPlayback(ReadOnlySpan<byte> asc)
    {
        var (index, channels) = ReadLayout(asc);
        if (index < FirstPlaybackIndex || index >= IndexedSampleRates.Length)
            throw new NotSupportedException("Unsupported AAC-LC sampling frequency index for Windows playback.");
        if (channels is not (1 or 2))
            throw new NotSupportedException("AAC-LC playback supports mono or stereo.");
        return (IndexedSampleRates[index], channels);
    }

    internal static void WriteWindowsPlaybackConfig(Span<byte> asc, int rate, int channels)
    {
        int index = IndexedSampleRates.IndexOf(rate);
        if (index < FirstPlaybackIndex)
            throw new NotSupportedException("Unsupported AAC-LC sample rate for Windows playback.");
        asc[0] = (byte)(0x10 | index >> 1);
        asc[1] = (byte)((index & 1) << 7 | channels << 3);
    }
#endif

    // Public stereo output must remain caller-owned even after a borrowed decode.
    // Mono always uses the preallocated coded block and expands only for public Decode.
    internal static short[] DecodeBuffer(int channels, bool borrow, ref short[]? scratch)
    {
        if (channels == 2 && !borrow) return new short[2048];
        return scratch ??= new short[1024 * channels];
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
