using System.Buffers;
using HaishinKit.Containers.MpegTs;

namespace HaishinKit.Playback;

// One pass through a TS file on the presentation worker. Audio can follow
// several pictures, so decode it as it arrives and defer blocking video calls.
internal sealed class FileMpegTsPlayback(
    FileMediaPlayer.FileDecoder decoder, FileMediaAudioDecoder audio,
    Action<TimeSpan> paceAudio, Action restartPresentation, CancellationToken token,
    ArrayPool<byte>? pool = null)
{
    private static readonly TimeSpan LookAhead = TimeSpan.FromMilliseconds(500);
    private const int MaxPictures = 32;
    private const int MaxBytes = 8 * 1024 * 1024;
    // Across all players the buckets retain less than 8 MiB. Larger pictures
    // get exact-sized arrays that the pool discards on return.
    private static readonly ArrayPool<byte> PictureBuffers = ArrayPool<byte>.Create(128 * 1024, MaxPictures);
    private readonly ArrayPool<byte> buffers = pool ?? PictureBuffers;
    private readonly TransportStreamReader reader = new() { IncludeUntimedAvc = true, PreserveRewoundVideoForOpus = true };
    private readonly MpegTsAvcRecovery recovery = new();
    private readonly Queue<(byte[] Buffer, int Length, TimeSpan Pts, TimeSpan? Dts, AvcRestart Restart)> pictures = new();
    private int queuedBytes;
    private bool hadOpus;
    private TimeSpan? gapEnd;

    internal bool ChangedTrack { get; private set; }

    internal void Decode(Stream input, byte[] buffer)
    {
        input.Position = 0;
        reader.TimelineReset += ResetTimeline;
        TransportStreamReader.AccessUnit push = Push;
        try
        {
            while (input.Read(buffer) is var n && n != 0)
            {
                token.ThrowIfCancellationRequested();
                reader.Push(buffer.AsSpan(0, n), push);
            }
            reader.Finish(push);
            audio.FinishTransport();
            FinishSegment();
        }
        finally
        {
            while (pictures.Count > 0) ReleasePicture();
        }
    }

    private void Push(bool video, ReadOnlySpan<byte> data, TimeSpan? pts, TimeSpan? dts, bool discontinuity)
    {
        if (!video)
        {
            hadOpus |= reader.AudioType == 0x06;
            audio.Transport(reader.AudioType, data, pts, discontinuity);
            return;
        }
        if (reader.VideoType != 0x1b) throw new InvalidDataException();
        ChangedTrack |= recovery.ObserveTrack(reader.VideoGeneration);
        data = recovery.Prepare(data, pts.HasValue, discontinuity, out var restart);
        if (pts is not { } timestamp) return;

        // Even a skipped picture advances decode time during a long IDR wait.
        var time = dts ?? timestamp;
        while (pictures.TryPeek(out var first) &&
            (time - (first.Dts ?? first.Pts) >= LookAhead ||
             (!data.IsEmpty && (pictures.Count >= MaxPictures || data.Length > MaxBytes - queuedBytes))))
            SubmitPicture();
        if (data.IsEmpty)
        {
            if (recovery.WaitingForIdr) WaitForIdr(timestamp, time);
            return;
        }

        gapEnd = null;
        if (data.Length > MaxBytes)
        {
            decoder.ForInput(restart).Push(data, timestamp, dts);
            return;
        }
        // The reader reuses its PES storage as soon as this callback returns.
        var buffer = buffers.Rent(data.Length);
        try
        {
            data.CopyTo(buffer);
            pictures.Enqueue((buffer, data.Length, timestamp, dts, restart));
        }
        catch
        {
            buffers.Return(buffer);
            throw;
        }
        queuedBytes += data.Length; // Look ahead by payload size, independent of bucket padding.
    }

    private void SubmitPicture()
    {
        token.ThrowIfCancellationRequested();
        // Keep the picture queued through the synchronous call. Decode's
        // finally also releases it if decoder setup, a restart or Push fails.
        var picture = pictures.Peek();
        decoder.ForInput(picture.Restart).Push(picture.Buffer.AsSpan(0, picture.Length), picture.Pts, picture.Dts);
        ReleasePicture();
    }

    private void ReleasePicture()
    {
        var picture = pictures.Dequeue();
        queuedBytes -= picture.Length;
        buffers.Return(picture.Buffer);
    }

    private void WaitForIdr(TimeSpan pts, TimeSpan decodeTime)
    {
        if (reader.AudioType != 0) gapEnd = pts;
        if (pictures.Count != 0) return;
        decoder.Drain();
        // No picture callbacks pace the worker during the gap.
        if (reader.AudioType != 0) paceAudio(decodeTime - LookAhead);
    }

    private void FinishSegment()
    {
        while (pictures.Count > 0) SubmitPicture();
        decoder.Drain();
        // Without a recovery IDR, play the remaining audio before a loop or reset.
        if (gapEnd is { } end) paceAudio(end);
        gapEnd = null;
    }

    private void ResetTimeline()
    {
        if (decoder.HasInput || pictures.Count != 0)
            recovery.Interrupt();
        // A PMT change can dispose the Opus decoder while its PCM still
        // belongs to queued or delayed pictures from the previous timeline.
        if (hadOpus || reader.AudioType == 0x06)
        {
            FinishSegment();
            restartPresentation();
            hadOpus = false;
        }
        audio.ResetTransport();
    }
}
