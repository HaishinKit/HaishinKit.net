using System.Buffers.Binary;
using HaishinKit.Codecs;

namespace HaishinKit.Playback;

// A PES contains whole Opus access units. Its PTS anchors the first unit.
internal sealed class MpegTsOpusPlayback(IDecodedAudioSink playback) : IDisposable
{
    private readonly AudioCodec decoder = AudioCodec.CreateOpusPlaybackDecoder();
    private readonly bool canObserve = playback.CanObserveDecoderAudio;
    private TimeSpan? anchor;
    private long frames;

    public void Push(ReadOnlySpan<byte> data, TimeSpan? pts)
    {
        if (pts.HasValue)
        {
            anchor = pts;
            frames = 0;
        }
        while (!data.IsEmpty)
        {
            if (data.Length < 3 || data[0] != 0x7f || (data[1] & 0xe0) != 0xe0)
                throw new InvalidDataException("Invalid MPEG-TS Opus control header.");
            int flags = data[1];
            int offset = 2;
            // Public file callers can pass spans larger than the TS reader's PES limit.
            long length = 0;
            while (offset < data.Length && data[offset] == 255)
            {
                length += 255;
                offset++;
            }
            if (offset == data.Length)
                throw new InvalidDataException("Missing MPEG-TS Opus payload length.");
            length += data[offset++];
            int startTrim = ReadTrim(data, ref offset, (flags & 0x10) != 0);
            int endTrim = ReadTrim(data, ref offset, (flags & 0x08) != 0);
            if ((flags & 0x04) != 0)
            {
                if (offset == data.Length)
                    throw new InvalidDataException("Missing MPEG-TS Opus extension length.");
                if (data[offset] >= data.Length - offset)
                    throw new InvalidDataException("Incomplete MPEG-TS Opus extension.");
                offset += 1 + data[offset];
            }
            if (length == 0 || length > data.Length - offset)
                throw new InvalidDataException("Invalid MPEG-TS Opus payload length.");

            var packet = data.Slice(offset, (int)length);
            ReadOnlySpan<short> observedPcm = default;
            int observedChannels = 0;
            short[] pcm = (canObserve
                ? decoder.Decode(packet, out observedPcm, out observedChannels)
                : decoder.DecodePlaybackOnly(packet)) ??
                throw new InvalidDataException("Invalid Opus packet.");
            if (pcm.Length == 0 || pcm.Length % decoder.PlaybackChannels != 0)
                throw new InvalidDataException("Expected complete Opus PCM frames.");
            int decoded = pcm.Length / decoder.PlaybackChannels;
            int retained = decoded - startTrim - endTrim;
            if (retained < 0)
                throw new InvalidDataException("MPEG-TS Opus trim exceeds the decoded duration.");
            if (canObserve && anchor is { } decoderOrigin)
            {
                long decoderTicks = (long)((Int128)frames * TimeSpan.TicksPerSecond / decoder.SampleRate);
                playback.ObserveDecoderAudio(decoderOrigin + TimeSpan.FromTicks(decoderTicks), observedPcm, decoder.SampleRate, observedChannels);
            }

            if (retained > 0 && anchor is { } origin)
            {
                // The sender timestamps the encoded samples,
                // including encoder delay. Advance to the first retained sample.
                long ticks = (long)((Int128)(frames + startTrim) * TimeSpan.TicksPerSecond / decoder.SampleRate);
                playback.AddAudio(origin + TimeSpan.FromTicks(ticks),
                    retained == decoded ? pcm : pcm.AsSpan(startTrim * decoder.PlaybackChannels, retained * decoder.PlaybackChannels).ToArray());
            }
            frames += decoded;
            data = data[(offset + packet.Length)..];
        }
    }

    private static int ReadTrim(ReadOnlySpan<byte> data, ref int offset, bool present)
    {
        if (!present)
            return 0;
        if (data.Length - offset < 2)
            throw new InvalidDataException("Incomplete MPEG-TS Opus trim.");
        int trim = BinaryPrimitives.ReadUInt16BigEndian(data[offset..]) & 0x1fff;
        offset += 2;
        return trim;
    }

    public void Dispose() => decoder.Dispose();
}
