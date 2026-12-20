using System.IO;

namespace HaishinKit.Codecs;

// Reads the sequence header emitted by the realtime libaom bridge.
internal static class Av1Configuration
{
    internal static byte[] FromKeyFrame(ReadOnlySpan<byte> accessUnit, bool highBitDepth = false)
    {
        while (!accessUnit.IsEmpty)
        {
            ReadOnlySpan<byte> obu = accessUnit;
            byte header = accessUnit[0];
            int headerLength = (header & 4) != 0 ? 2 : 1;
            if ((header & 0x83) != 2 || accessUnit.Length <= headerLength)
                throw new InvalidDataException("Expected an AV1 OBU with a size field.");

            accessUnit = accessUnit[headerLength..];
            int length = ReadObuSize(ref accessUnit);
            if (length > accessUnit.Length)
                throw new InvalidDataException("Truncated AV1 OBU.");

            if (((header >> 3) & 15) == 1)
            {
                var bits = new SequenceBits(accessUnit[..length]);
                int profile = bits.Read(3);
                bits.Read(1); // still_picture
                bool reduced = bits.Read(1) != 0;
                if (profile != 0)
                    throw new InvalidDataException("The managed encoder requires an AV1 Main profile sequence.");

                if (!reduced)
                {
                    if (bits.Read(1) != 0)
                        throw new InvalidDataException("Unexpected timing information from the managed AV1 encoder.");
                    bits.Read(1); // initial_display_delay_present_flag
                    bits.Read(5); // operating_points_cnt_minus_1
                    bits.Read(12); // operating_point_idc[0]
                }
                int level = bits.Read(5);
                int tier = !reduced && level > 7 ? bits.Read(1) : 0;
                int obuLength = obu.Length - accessUnit.Length + length;

                // Version 1, Main profile, 4:2:0 chroma with unknown sample position.
                return [0x81, (byte)level, (byte)((tier << 7) | (highBitDepth ? 0x4c : 0x0c)), 0, .. obu[..obuLength]];
            }

            accessUnit = accessUnit[length..];
        }

        throw new InvalidDataException("The first managed AV1 keyframe is missing its sequence header.");
    }

    internal static int ReadObuSize(ref ReadOnlySpan<byte> data)
    {
        long value = 0;
        for (int shift = 0; shift < 56 && !data.IsEmpty; shift += 7)
        {
            byte next = data[0];
            data = data[1..];
            value |= (long)(next & 0x7f) << shift;
            if ((next & 0x80) == 0 && value <= int.MaxValue)
                return (int)value;
        }
        throw new InvalidDataException("Invalid AV1 OBU size.");
    }

    internal ref struct SequenceBits
    {
        private readonly ReadOnlySpan<byte> data;
        private int offset;

        internal SequenceBits(ReadOnlySpan<byte> data) => this.data = data;

        internal int Read(int count)
        {
            if (offset + count > data.Length * 8L)
                throw new InvalidDataException("Truncated AV1 sequence header.");

            int value = 0;
            for (int i = 0; i < count; i++, offset++)
                value = (value << 1) | ((data[offset / 8] >> (7 - (offset % 8))) & 1);
            return value;
        }
    }
}
