namespace HaishinKit.Playback;

internal enum AvcRestart { None, Reset, NewTrack }

// Classify pictures in transport order. File playback can defer the decoder
// operation with the accepted picture while SRT applies it immediately.
internal sealed class MpegTsAvcRecovery
{
    private AvcRecovery parameters = new();
    private AvcRestart pending;

    internal int Generation { get; private set; }
    internal bool WaitingForIdr => pending != AvcRestart.None;

    internal bool ObserveTrack(int generation)
    {
        if (Generation == generation) return false;
        Generation = generation;
        if (generation == 1) return false; // Only the initial selection is uninterrupted.

        // A PID may disappear and return before the next video PES.
        parameters = new();
        pending = AvcRestart.NewTrack;
        return true;
    }

    internal void Interrupt()
    {
        if (!WaitingForIdr) pending = AvcRestart.Reset;
    }

    internal ReadOnlySpan<byte> Prepare(ReadOnlySpan<byte> data, bool timed, bool discontinuity, out AvcRestart restart)
    {
        if (discontinuity) Interrupt();
        data = parameters.Prepare(data, WaitingForIdr, timed);
        restart = AvcRestart.None;
        if (!data.IsEmpty)
        {
            restart = pending;
            pending = AvcRestart.None;
        }
        return data;
    }
}
