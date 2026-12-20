namespace HaishinKit.Codecs;

// AV1 section 5.5. The live decoder receives low-overhead temporal units,
// not an MP4 track. Build av1C from the actual sequence, never from RTMP hints.
internal sealed record Av1HardwareFormat(int Width, int Height, int Matrix, byte[] Config)
{
    internal static ReadOnlySpan<byte> Sequence(ReadOnlySpan<byte> unit, out int sampleOffset)
    {
        ReadOnlySpan<byte> sequence = default;
        int length = unit.Length;
        sampleOffset = 0;
        while (!unit.IsEmpty)
        {
            var obu = unit;
            byte header = obu[0];
            int prefix = (header & 4) == 0 ? 1 : 2;
            if ((header & 0x83) != 2 || obu.Length <= prefix) throw new InvalidDataException("Invalid AV1 OBU header.");
            unit = obu[prefix..];
            int size = Av1Configuration.ReadObuSize(ref unit);
            if (size > unit.Length) throw new InvalidDataException("Truncated AV1 OBU.");
            unit = unit[size..];
            switch ((header >> 3) & 15)
            {
                case 1:
                    sequence = obu[..(obu.Length - unit.Length)];
                    break;
                case 2:
                    // RTMP can prepend configOBUs before a temporal delimiter.
                    // VideoToolbox consumes the configuration through av1C.
                    sampleOffset = length - unit.Length;
                    break;
                case 3 or 6 or 7:
                    return sequence;
            }
        }
        return sequence;
    }

    internal static Av1HardwareFormat Parse(ReadOnlySpan<byte> sequence, bool hlg)
    {
        if (sequence.Length is 0 or > 65532) throw new InvalidDataException("Missing or oversized AV1 sequence header.");
        var payload = sequence[(1 + ((sequence[0] >> 2) & 1))..];
        Av1Configuration.ReadObuSize(ref payload);
        var bits = new Av1Configuration.SequenceBits(payload);
        if (bits.Read(3) != 0) throw new NotSupportedException("Expected AV1 Main profile.");
        bits.Read(1); // still_picture
        bool reduced = bits.Read(1) != 0;
        int level, tier = 0;
        if (reduced) level = bits.Read(5);
        else
        {
            int bufferDelayBits = 0;
            if (bits.Read(1) != 0) // timing_info_present_flag
            {
                bits.Read(32); bits.Read(32); // display tick and time scale
                if (bits.Read(1) != 0)
                {
                    int zeros = 0;
                    while (zeros < 32 && bits.Read(1) == 0) zeros++;
                    if (zeros < 32) bits.Read(zeros); // num_ticks_per_picture_minus_1 (uvlc)
                }
                if (bits.Read(1) != 0)
                {
                    bufferDelayBits = bits.Read(5) + 1;
                    bits.Read(32); bits.Read(10);
                }
            }
            bool delay = bits.Read(1) != 0;
            if (bits.Read(5) != 0) throw new NotSupportedException("AV1 layers require software decoding.");
            bits.Read(12);
            level = bits.Read(5);
            if (level > 7) tier = bits.Read(1);
            if (bufferDelayBits != 0 && bits.Read(1) != 0)
            {
                bits.Read(bufferDelayBits); bits.Read(bufferDelayBits); bits.Read(1);
            }
            if (delay && bits.Read(1) != 0) bits.Read(4);
        }
        int widthBits = bits.Read(4) + 1, heightBits = bits.Read(4) + 1;
        int width = bits.Read(widthBits) + 1, height = bits.Read(heightBits) + 1;
        if (width > 8192 || height > 8192 || ((width | height) & 1) != 0)
            throw new NotSupportedException("Expected even AV1 dimensions up to 8192.");
        if (!reduced && bits.Read(1) != 0) bits.Read(7); // frame IDs
        bits.Read(3); // superblock and intra filters
        if (!reduced)
        {
            bits.Read(4); // inter prediction tools
            bool orderHint = bits.Read(1) != 0;
            if (orderHint) bits.Read(2);
            bool screenTools = bits.Read(1) != 0 || bits.Read(1) != 0;
            if (screenTools && bits.Read(1) == 0) bits.Read(1); // force_integer_mv
            if (orderHint) bits.Read(3);
        }
        bits.Read(3); // superres, CDEF, restoration
        bool tenBit = bits.Read(1) != 0;
        if (tenBit != hlg || bits.Read(1) != 0) throw new NotSupportedException("Unexpected AV1 depth or monochrome.");
        int primaries = 2, transfer = 2, matrix = 2;
        if (bits.Read(1) != 0)
        {
            primaries = bits.Read(8);
            transfer = bits.Read(8);
            matrix = bits.Read(8);
        }
        if (bits.Read(1) != 0 || (hlg ? (primaries, transfer, matrix) != (9, 18, 9)
            : matrix is not (1 or 2 or 5 or 6) || transfer is 16 or 18))
            throw new NotSupportedException("Unsupported AV1 color or range.");
        int chromaPosition = bits.Read(2);
        return new(width, height, matrix,
            [0x81, (byte)level, (byte)((tier << 7) | (tenBit ? 0x4c : 0x0c) | chromaPosition), 0, .. sequence]);
    }
}
