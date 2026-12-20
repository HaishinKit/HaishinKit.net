using System.Buffers.Binary;

namespace HaishinKit.Streaming.Rtmp;

// The outer RTMP timestamp remains in milliseconds. A modifier affects exactly one FLV tag.
internal static class RtmpModEx
{
    internal const int Capabilities = 0x04 | 0x08;
    private const int Modifier = 7;
    private const int PrefixLength = 5;

    internal static int Reserve(MemoryStream packet, StreamSample sample, bool enabled)
    {
        if (!enabled || sample.PresentationTime < TimeSpan.Zero) return 0;
        int nanos = (int)(sample.PresentationTime.Ticks % TimeSpan.TicksPerMillisecond) * 100 +
            sample.NanosecondRemainder;
        if (nanos != 0) packet.Position = PrefixLength;
        return nanos;
    }

    // Prefix space was reserved before packetizing so even large keyframes never need copying.
    internal static void Finish(MemoryStream packet, int nanos)
    {
        if (nanos == 0) return;
        Span<byte> header = packet.GetBuffer();
        header[0] = (byte)((header[PrefixLength] & 0xf0) | Modifier);
        header[1] = 2; // UI8 length minus one
        header[2] = (byte)(nanos >> 16);
        header[3] = (byte)(nanos >> 8);
        header[4] = (byte)nanos;
        header[PrefixLength] &= 15; // TimestampOffsetNano (0), then the original packet type.
    }

    // Return the index of the final control byte. Its low nibble replaces the outer packet type.
    internal static int Read(ReadOnlySpan<byte> data, out int? nanos)
    {
        nanos = null;
        int cursor = 0;
        while ((data[cursor] & 15) == Modifier)
        {
            if (++cursor >= data.Length)
                throw new InvalidDataException("Missing ModEx length.");
            int length = data[cursor++] + 1;
            if (length == 256)
            {
                if (data.Length - cursor < 2)
                    throw new InvalidDataException("Missing extended ModEx length.");
                length = BinaryPrimitives.ReadUInt16BigEndian(data[cursor..]) + 1;
                cursor += 2;
            }
            if (length >= data.Length - cursor)
                throw new InvalidDataException("Incomplete ModEx data or control byte.");
            int start = cursor;
            cursor += length;
            if (data[cursor] >> 4 != 0) continue; // Unknown modifier with a known length.
            if (length < 3)
                throw new InvalidDataException("Incomplete nanosecond timestamp offset.");
            nanos = RtmpChunks.Read24(data[start..]);
            if (nanos > 999_999)
                throw new InvalidDataException("Invalid nanosecond timestamp offset.");
        }
        if (data.Length - cursor < 5)
            throw new InvalidDataException("Missing FourCC after ModEx.");
        return cursor;
    }
}
