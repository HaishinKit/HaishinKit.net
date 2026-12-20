#if !WINDOWS
namespace HaishinKit.Playback;

// ADTS frames may span PES packets. A PES timestamp belongs to the first frame starting in it.
internal sealed class AdtsAacPlayback(IDecodedAudioSink playback) : IDisposable
{
    private readonly AacPlayback audio = new(playback);
    private readonly byte[] frame = new byte[8191 + 7];
    private int buffered;
    private bool synchronized;
    private readonly Queue<(long Offset, TimeSpan Pts)> markers = new();
    private long frameOffset;
    private TimeSpan? nextPts;
    private long remainder;

    public void Push(ReadOnlySpan<byte> data, TimeSpan? pts)
    {
        if (pts.HasValue) markers.Enqueue((frameOffset + buffered, pts.Value));
        Span<byte> config = stackalloc byte[2];
        while (!data.IsEmpty || buffered >= 7)
        {
            while (markers.TryPeek(out var marker) && marker.Offset <= frameOffset)
            {
                nextPts = markers.Dequeue().Pts;
                remainder = 0;
            }
            if (buffered < 7)
            {
                int prefix = Math.Min(7 - buffered, data.Length);
                data[..prefix].CopyTo(frame.AsSpan(buffered));
                buffered += prefix;
                data = data[prefix..];
                if (buffered < 7) return;
            }
            int header = (frame[1] & 1) == 0 ? 9 : 7;
            int length = FrameLength(frame);
            if (!synchronized)
            {
                // Confirm a second header before trusting a sync word in a partial PES.
                if (length > 0)
                {
                    int take = Math.Min(Math.Max(0, length + 7 - buffered), data.Length);
                    data[..take].CopyTo(frame.AsSpan(buffered));
                    data = data[take..];
                    buffered += take;
                    if (buffered < length + 7) return;
                }
                if (length == 0 || FrameLength(frame.AsSpan(length)) == 0)
                {
                    int skip = frame.AsSpan(1, buffered - 1).IndexOf((byte)0xff);
                    skip = skip < 0 ? buffered : skip + 1;
                    buffered -= skip;
                    frame.AsSpan(skip, buffered).CopyTo(frame);
                    frameOffset += skip;
                    continue;
                }
                synchronized = true;
            }
            if (length == 0)
                throw new NotSupportedException("MPEG-TS playback requires single-block ADTS AAC-LC.");
            if (buffered < length)
            {
                int copied = Math.Min(length - buffered, data.Length);
                data[..copied].CopyTo(frame.AsSpan(buffered));
                buffered += copied;
                data = data[copied..];
                if (buffered < length) return;
            }

            int frequency = (frame[2] >> 2) & 15;
            int channels = (frame[2] & 1) << 2 | frame[3] >> 6;
            config[0] = (byte)(0x10 | frequency >> 1);
            config[1] = (byte)((frequency & 1) << 7 | channels << 3);
            audio.Configure(config);
            if (nextPts is { } position)
            {
                audio.DecodeAac(frame.AsSpan(header, length - header), position);
                long ticks = 1024L * TimeSpan.TicksPerSecond + remainder;
                nextPts = position + TimeSpan.FromTicks(ticks / audio.SampleRate);
                remainder = ticks % audio.SampleRate;
            }
            buffered -= length;
            if (buffered > 0) frame.AsSpan(length, buffered).CopyTo(frame);
            frameOffset += length;
        }
    }

    private static int FrameLength(ReadOnlySpan<byte> header)
    {
        if (header[0] != 0xff || (header[1] & 0xf6) != 0xf0 || header[2] >> 6 != 1 ||
            (header[6] & 3) != 0 || ((header[2] >> 2) & 15) > 12) return 0;
        int size = (header[3] & 3) << 11 | header[4] << 3 | header[5] >> 5;
        return size > ((header[1] & 1) == 0 ? 9 : 7) ? size : 0;
    }

    public void Dispose() => audio.Dispose();
}
#endif
