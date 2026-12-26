namespace HaishinKit.Mixer.Audio;

// Only arm the deadline when PCM is ready and the output has no room.
internal struct SpeakerWriteTimeout
{
    internal const int Milliseconds = 3000;
    private long? blockedSince;

    private static IOException Failure(string backend) =>
        new($"The {backend} speaker stopped responding.",
            new TimeoutException("Speaker output made no progress for three seconds."));

    internal int Remaining(string backend, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        long now = Environment.TickCount64;
        blockedSince ??= now;
        long elapsed = now - blockedSince.Value;
        if (elapsed >= Milliseconds) throw Failure(backend);
        return Milliseconds - (int)elapsed;
    }

    // Native queue owners can observe partial progress within a blocking write.
    internal static bool CheckTransfer(int result, string backend, CancellationToken cancellation,
        CancellationToken disconnected)
    {
        if (result == 1) return true;
        if (result == 0) return false;
        if (result == -2)
        {
            cancellation.ThrowIfCancellationRequested();
            disconnected.ThrowIfCancellationRequested();
            throw Failure(backend);
        }
        throw new IOException($"{backend} speaker transfer failed ({result}).");
    }
}
