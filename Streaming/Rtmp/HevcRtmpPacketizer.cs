using System.Buffers.Binary;
using HaishinKit.Codecs;

namespace HaishinKit.Streaming.Rtmp;

// Enhanced FLV payloads for RTMP.
internal sealed class HevcRtmpPacketizer
{
    private readonly byte[][] parameters = new byte[3][];
    private bool writeConfiguration = true;

    public HevcRtmpPacketizer(ReadOnlyMemory<byte> header)
    {
        foreach (var unit in AnnexB.Enumerate(header))
            RememberParameter(unit);
    }

    public byte[]? WriteFrame(ReadOnlyMemory<byte> sample, int offset, MemoryStream frame)
    {
        int start = (int)frame.Position;
        frame.WriteByte(0); // Set the frame type once all NAL units have been examined.
        frame.Write("hvc1"u8);
        if (offset != 0)
            frame.Write([unchecked((byte)(offset >> 16)), unchecked((byte)(offset >> 8)), unchecked((byte)offset)]);
        Span<byte> length = stackalloc byte[4];
        bool picture = false;
        bool key = false;
        foreach (var unit in AnnexB.Enumerate(sample))
        {
            int type = RememberParameter(unit);
            picture |= type is >= 0 and <= 31;
            key |= type is >= 16 and <= 23;
            BinaryPrimitives.WriteInt32BigEndian(length, unit.Length);
            frame.Write(length);
            frame.Write(unit.Span);
        }
        if (!picture)
        {
            frame.SetLength(0);
            return null;
        }
        if (parameters[0] == null || parameters[1] == null || parameters[2] == null)
            throw new InvalidDataException("The HEVC encoder did not supply VPS, SPS, and PPS.");

        byte[]? configuration = writeConfiguration ? CreateConfiguration() : null;
        writeConfiguration = false;
        frame.GetBuffer()[start] = (byte)((key ? 0x90 : 0xa0) | (offset == 0 ? 3 : 1));
        return configuration;
    }

    private int RememberParameter(ReadOnlyMemory<byte> unit)
    {
        if (unit.Length < 2)
            throw new InvalidDataException("Invalid HEVC NAL header.");
        int type = (unit.Span[0] >> 1) & 63;
        if (type is >= 32 and <= 34 && (parameters[type - 32] is not { } previous || !unit.Span.SequenceEqual(previous)))
        {
            parameters[type - 32] = unit.ToArray();
            writeConfiguration = true;
        }
        return type;
    }

    private byte[] CreateConfiguration()
    {
        // SPS begins with the temporal-layer flags followed by general profile_tier_level.
        Span<byte> sps = new byte[parameters[1].Length - 2];
        int size = 0;
        int zeros = 0;
        foreach (byte value in parameters[1].AsSpan(2))
        {
            if (zeros == 2 && value == 3)
            {
                zeros = 0;
                continue;
            }
            sps[size++] = value;
            zeros = value == 0 ? zeros + 1 : 0;
        }
        if (size < 13)
            throw new InvalidDataException("The HEVC SPS does not contain profile and level information.");

        int subLayers = (sps[0] >> 1) & 7;
        var fields = new SpsFields(sps[..size], 104);
        uint layerFlags = fields.Read(subLayers * 2);
        if (subLayers > 0)
            fields.Read((8 - subLayers) * 2);
        for (int layer = subLayers - 1; layer >= 0; layer--)
        {
            if ((layerFlags & (2u << (layer * 2))) != 0)
            {
                fields.Read(32);
                fields.Read(32);
                fields.Read(24);
            }
            if ((layerFlags & (1u << (layer * 2))) != 0)
                fields.Read(8);
        }
        fields.ReadUnsigned(); // SPS ID
        uint chroma = fields.ReadUnsigned();
        if (chroma == 3)
            fields.Read(1); // separate_colour_plane_flag
        fields.ReadUnsigned(); // picture width
        fields.ReadUnsigned(); // picture height
        if (fields.Read(1) != 0)
            for (int i = 0; i < 4; i++)
                fields.ReadUnsigned(); // conformance window offsets
        uint lumaDepth = fields.ReadUnsigned();
        uint chromaDepth = fields.ReadUnsigned();
        if (chroma > 3 || lumaDepth > 7 || chromaDepth > 7)
            throw new InvalidDataException("The HEVC SPS cannot be represented in the decoder configuration.");

        using var configuration = new MemoryStream();
        configuration.WriteByte(0x90); // Enhanced SequenceStart.
        configuration.Write("hvc1"u8);
        configuration.WriteByte(1);
        configuration.Write(sps[1..13]);
        configuration.Write([0xf0, 0, 0xfc, (byte)(0xfc | chroma),
            (byte)(0xf8 | lumaDepth), (byte)(0xf8 | chromaDepth), 0, 0]);
        int temporalLayers = subLayers + 1;
        configuration.WriteByte((byte)((temporalLayers << 3) | ((sps[0] & 1) << 2) | 3));
        configuration.WriteByte(3);
        Span<byte> length = stackalloc byte[2];
        for (int index = 0; index < parameters.Length; index++)
        {
            var unit = parameters[index];
            configuration.Write([(byte)(0x80 | (32 + index)), 0, 1]);
            BinaryPrimitives.WriteUInt16BigEndian(length, checked((ushort)unit.Length));
            configuration.Write(length);
            configuration.Write(unit);
        }
        return configuration.ToArray();
    }

    private ref struct SpsFields(ReadOnlySpan<byte> bytes, int bitOffset)
    {
        private readonly ReadOnlySpan<byte> data = bytes;
        private int offset = bitOffset;

        public uint Read(int count)
        {
            if (offset + count > data.Length * 8)
                throw new InvalidDataException("Truncated HEVC SPS.");
            uint value = 0;
            for (int i = 0; i < count; i++, offset++)
                value = (value << 1) | (uint)((data[offset / 8] >> (7 - offset % 8)) & 1);
            return value;
        }

        public uint ReadUnsigned()
        {
            int zeros = 0;
            while (Read(1) == 0)
                if (++zeros == 32)
                    throw new InvalidDataException("HEVC SPS field exceeds 32 bits.");
            return ((1u << zeros) - 1) + Read(zeros);
        }
    }
}
