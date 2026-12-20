using System.Buffers.Binary;

namespace HaishinKit.Codecs;

// Convert Annex B access units to length-prefixed AVC samples and avcC configuration.
internal sealed class AvcPacketizer
{
    private byte[]? sps;
    private byte[]? pps;
    private bool sentConfiguration;
    private readonly bool fixedParameterSets;
    internal bool RefreshConfiguration { get; set; }

    internal AvcPacketizer(byte[]? sequenceHeader, bool fixedParameterSets = false)
    {
        this.fixedParameterSets = fixedParameterSets;
        if (sequenceHeader is not null)
        {
            foreach (ReadOnlyMemory<byte> unit in AnnexB.Enumerate(sequenceHeader))
                ReadParameterSet(unit);
        }
    }

    internal byte[]? WriteFrame(ReadOnlyMemory<byte> sample, MemoryStream frame, out bool keyframe,
        ReadOnlySpan<byte> configurationPrefix = default)
    {
        keyframe = false;
        bool hasPicture = false;
        Span<byte> length = stackalloc byte[4];
        foreach (ReadOnlyMemory<byte> unit in AnnexB.Enumerate(sample))
        {
            int type = unit.Span[0] & 31;
            if (type is 7 or 8)
            {
                ReadParameterSet(unit);
                continue;
            }

            hasPicture |= type is 1 or 5;
            keyframe |= type == 5;
            BinaryPrimitives.WriteInt32BigEndian(length, unit.Length);
            frame.Write(length);
            frame.Write(unit.Span);
        }

        if (!hasPicture)
        {
            frame.SetLength(0);
            return null;
        }
        byte[]? config = sentConfiguration ? null : MakeConfiguration(configurationPrefix);
        sentConfiguration = true;
        return config;
    }

    private void ReadParameterSet(ReadOnlyMemory<byte> unit)
    {
        int type = unit.Span[0] & 31;
        if (type is not (7 or 8)) return;
        ref byte[]? stored = ref (type == 7 ? ref sps : ref pps);
        if (stored != null && !fixedParameterSets && !RefreshConfiguration && unit.Span.SequenceEqual(stored)) return;
        if (stored != null && (fixedParameterSets || RefreshConfiguration))
        {
            if (unit.Span.TrimEnd((byte)0).SequenceEqual(stored.AsSpan().TrimEnd((byte)0))) return;
            // A single avc1 sample entry cannot carry a later replacement SPS or PPS.
            if (fixedParameterSets)
                throw new InvalidDataException("This MP4 recording requires one fixed H.264 SPS and PPS.");
            // An encoder restart can change the SPS or PPS. Send both before the next picture.
            sentConfiguration = false;
        }
        stored = unit.ToArray();
    }

    private byte[] MakeConfiguration(ReadOnlySpan<byte> prefix)
    {
        if (sps is not { Length: >= 4 } || pps is null)
            throw new InvalidDataException("The H.264 encoder did not provide SPS and PPS.");

        using var config = new MemoryStream();
        config.Write(prefix);
        config.Write([1, sps[1], sps[2], sps[3], 0xff, 0xe1]);
        Span<byte> length = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(length, checked((ushort)sps.Length));
        config.Write(length);
        config.Write(sps);
        config.WriteByte(1);
        BinaryPrimitives.WriteUInt16BigEndian(length, checked((ushort)pps.Length));
        config.Write(length);
        config.Write(pps);
        return config.ToArray();
    }
}
