namespace HaishinKit.Playback;

// An ADTS frame may span several PES packets. Each PTS applies to the first
// frame starting at or after its byte offset, never to a frame in progress.
internal sealed class AdtsAacPlayback(IDecodedAudioSink playback) : IDisposable
{
    private readonly IAacPlayback audio = IAacPlayback.Create(playback, initializeRuntime: false);
    private const int HeaderSize = 7;
    private const int MaxFrameSize = 8191;
    private byte[]? buffer;
    private int buffered;
    private bool synchronized;
    private readonly Queue<(long Offset, TimeSpan Pts)> markers = new();
    private long offset;
    private TimeSpan? pendingPts;
    private TimeSpan? nextPts;
    private int sampleRate;
    private long remainder;

    public void Push(ReadOnlySpan<byte> data, TimeSpan? pts)
    {
        // Empty PES payloads can update the same byte position repeatedly.
        if (pts.HasValue) pendingPts = pts;
        if (data.IsEmpty) return;
        if (pendingPts.HasValue)
        {
            markers.Enqueue((offset + buffered, pendingPts.Value));
            pendingPts = null;
        }

        while (buffered != 0)
        {
            int take = Math.Min(buffer!.Length - buffered, data.Length);
            data[..take].CopyTo(buffer.AsSpan(buffered));
            buffered += take;
            data = data[take..];
            int used = Consume(buffer.AsSpan(0, buffered), final: false);
            buffered -= used;
            if (buffered != 0 && used != 0) buffer.AsSpan(used, buffered).CopyTo(buffer);
            if (data.IsEmpty) return;
        }

        // Complete frames go straight to the decoder. Retain at most one
        // 13-bit frame length plus the next header for sync confirmation.
        data = data[Consume(data, final: false)..];
        if (data.IsEmpty) return;
        buffer ??= new byte[MaxFrameSize + HeaderSize];
        data.CopyTo(buffer);
        buffered = data.Length;
    }

    public void Finish()
    {
        if (buffered != 0) Consume(buffer.AsSpan(0, buffered), final: true);
        buffered = 0;
        pendingPts = null;
        markers.Clear();
    }

    private int Consume(ReadOnlySpan<byte> data, bool final)
    {
        // Only a PTS at the candidate's start permits immediate playback.
        // A timestamp in a later fragment still belongs to the next frame.
        Advance(0);
        int used = synchronized ? 0 : FindSync(data, final);
        if (used > 0) Advance(used);
        while (synchronized && data.Length - used >= HeaderSize)
        {
            var frame = data[used..];
            int length = FrameLength(frame);
            if (length == 0 || !IsSingleBlockAacLc(frame))
                throw new NotSupportedException("MPEG-TS playback requires single-block ADTS AAC-LC.");
            if (length > frame.Length) break;
            Decode(frame[..length]);
            used += length;
            Advance(length);
        }
        return used;
    }

    private void Advance(int bytes)
    {
        offset += bytes;
        // At most one marker per retained byte, even during a long sync search.
        while (markers.TryPeek(out var marker) && marker.Offset <= offset)
        {
            nextPts = markers.Dequeue().Pts;
            remainder = 0;
        }
    }

    private int FindSync(ReadOnlySpan<byte> data, bool final)
    {
        int keep = data.Length;
        for (int i = 0; i < data.Length; i++)
        {
            int skip = data[i..].IndexOf((byte)0xff);
            if (skip < 0) break;
            i += skip;
            var candidate = data[i..];
            if (candidate.Length < HeaderSize) return Math.Min(keep, i);
            int length = FrameLength(candidate);
            if (length == 0) continue;

            int tail = candidate.Length - length;
            if (tail >= HeaderSize)
            {
                var next = candidate[length..];
                // Skip a stray unsupported header before valid AAC-LC. Two
                // consecutive unsupported headers establish sync and fail
                // explicitly instead of silently skipping the entire stream.
                if (FrameLength(next) == 0 || (!IsSingleBlockAacLc(candidate) && IsSingleBlockAacLc(next)))
                    continue;
            }
            else
            {
                // A false sync word can claim an 8191-byte frame. Keep looking
                // inside it without losing a split header. Wait for confirmation
                // unless this is one complete, timed first frame or end of stream.
                keep = Math.Min(keep, i);
                if (tail < 0 || (tail > 0 && candidate[length] != 0xff)) continue;
                bool timedFirstFrame = offset + i == 0 && nextPts.HasValue && tail == 0 && IsSingleBlockAacLc(candidate);
                if (!final && !timedFirstFrame) continue;
            }
            synchronized = true;
            return i;
        }
        return keep;
    }

    private void Decode(ReadOnlySpan<byte> frame)
    {
        int frequency = (frame[2] >> 2) & 15;
        int channels = (frame[2] & 1) << 2 | frame[3] >> 6;
        audio.Configure([(byte)(0x10 | frequency >> 1), (byte)((frequency & 1) << 7 | channels << 3)]);
        if (nextPts is not { } position) return;
        if (sampleRate != audio.SampleRate)
        {
            sampleRate = audio.SampleRate;
            remainder = 0;
        }
        long ticks = 1024L * TimeSpan.TicksPerSecond + remainder;
        long duration = ticks / sampleRate;
        audio.DecodeAac(frame[HeaderLength(frame)..], position, duration);
        nextPts = position + TimeSpan.FromTicks(duration);
        remainder = ticks % sampleRate;
    }

    private static int HeaderLength(ReadOnlySpan<byte> header) => (header[1] & 1) == 0 ? 9 : HeaderSize;

    private static bool IsSingleBlockAacLc(ReadOnlySpan<byte> header) =>
        header[2] >> 6 == 1 && (header[6] & 3) == 0;

    private static int FrameLength(ReadOnlySpan<byte> header)
    {
        if (header[0] != 0xff || (header[1] & 0xf6) != 0xf0 || ((header[2] >> 2) & 15) > 12) return 0;
        int size = (header[3] & 3) << 11 | header[4] << 3 | header[5] >> 5;
        return size > HeaderLength(header) ? size : 0;
    }

    public void Dispose() => audio.Dispose();
}
