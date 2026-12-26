namespace HaishinKit.Mixer.Audio;

// Track a single interleaved PCM16 block while a non-blocking output drains it.
internal ref struct SpeakerWriteProgress
{
    const int Channels = 2;
    internal const int BytesPerFrame = Channels * sizeof(short);
    ReadOnlySpan<short> remaining;
    SpeakerWriteTimeout timeout;

    internal SpeakerWriteProgress(short[] samples, string provider)
    {
        SpeakerSource.ValidateBlock(samples, provider);
        remaining = samples;
    }

    internal readonly bool HasRemaining => !remaining.IsEmpty;

    internal readonly ReadOnlySpan<short> Writable(nuint availableFrames, out uint frames)
    {
        frames = (uint)Math.Min(availableFrames, (nuint)(remaining.Length / Channels));
        return remaining[..((int)frames * Channels)];
    }

    internal int WaitMilliseconds(string backend, CancellationToken token) => timeout.Remaining(backend, token);

    // Only a successful native write advances the block and resets the stall deadline.
    internal void Advance(uint frames)
    {
        remaining = remaining[((int)frames * Channels)..];
        timeout = default;
    }
}
