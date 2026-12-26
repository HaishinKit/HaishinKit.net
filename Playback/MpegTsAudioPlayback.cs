namespace HaishinKit.Playback;

// Owns the decoder history and timestamps for one selected MPEG-TS audio track.
internal sealed class MpegTsAudioPlayback(IDecodedAudioSink playback) : IDisposable
{
    private AdtsAacPlayback? adts;
    private MpegTsOpusPlayback? opus;

    public void Push(byte type, ReadOnlySpan<byte> data, TimeSpan? pts, bool discontinuity)
    {
        if (discontinuity) Reset();
        if (type == 0x0f)
            (adts ??= new(playback)).Push(data, pts);
        else if (type == 0x06)
            (opus ??= new(playback)).Push(data, pts);
    }

    public void Finish() => adts?.Finish();

    public void Reset()
    {
        using var previousAdts = adts;
        using var previousOpus = opus;
        adts = null;
        opus = null;
    }

    public void Dispose() => Reset();
}
