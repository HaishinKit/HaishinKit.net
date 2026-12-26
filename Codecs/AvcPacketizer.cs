using System.Buffers.Binary;

namespace HaishinKit.Codecs;

// Convert Annex B access units to length-prefixed AVC samples and avcC configuration.
internal sealed class AvcPacketizer
{
    private byte[]? sps;
    private byte[]? pps;
    private bool sentConfiguration;
    private readonly bool forMp4;
    internal bool RefreshConfiguration { get; set; }

    // Keep the constructor used by separately packaged RTMP assemblies.
    internal AvcPacketizer(byte[]? sequenceHeader, bool fixedParameterSets = false)
        : this(sequenceHeader.AsMemory(), fixedParameterSets) { }

    internal AvcPacketizer(ReadOnlyMemory<byte> sequenceHeader, bool forMp4)
    {
        this.forMp4 = forMp4;
        foreach (ReadOnlyMemory<byte> unit in AnnexB.Enumerate(sequenceHeader))
            ReadParameterSet(unit);
    }

    internal byte[]? WriteFrame(ReadOnlyMemory<byte> sample, MemoryStream frame, out bool keyframe,
        ReadOnlySpan<byte> configurationPrefix = default)
    {
        keyframe = false;
        bool hasPicture = false;
        bool hasUnit = false;
        Span<byte> length = stackalloc byte[4];
        foreach (ReadOnlyMemory<byte> unit in AnnexB.Enumerate(sample))
        {
            hasUnit = true;
            int type = unit.Span[0] & 31;
            if (type is 7 or 8)
            {
                ReadParameterSet(unit);
                continue;
            }

            if (forMp4 && type is >= 1 and <= 5)
            {
                if (type is >= 2 and <= 4)
                    throw new InvalidDataException("MP4 recording does not support data-partitioned H.264 slices.");
                // Check each slice in order. A later IDR or parameter set cannot repair an earlier slice.
                if ((unit.Span[0] & 0x80) != 0 || unit.Span.TrimEnd((byte)0).Length < 2)
                    throw new InvalidDataException("Invalid or empty H.264 slice.");
                if (!sentConfiguration && type != 5)
                    throw new InvalidDataException("The first H.264 picture must be an IDR.");
                if (sps == null || pps == null)
                    throw new InvalidDataException("The first H.264 picture requires SPS and PPS.");
                if (hasPicture && keyframe != (type == 5))
                    throw new InvalidDataException("An MP4 sample cannot mix IDR and non-IDR slices.");
            }

            hasPicture |= type is 1 or 5;
            keyframe |= type == 5;
            BinaryPrimitives.WriteInt32BigEndian(length, unit.Length);
            frame.Write(length);
            frame.Write(unit.Span);
        }

        if (!hasPicture)
        {
            if (forMp4 && !hasUnit)
                throw new InvalidDataException("MP4 requires Annex B H.264 NAL units.");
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
        var bytes = unit.Span;
        if (forMp4)
        {
            // Annex B trailing_zero_8bits are neither RBSP data nor part of the avcC length.
            bytes = bytes.TrimEnd((byte)0);
            if ((bytes[0] & 0x80) != 0 || bytes.Length < (type == 7 ? 5 : 2) || bytes.Length > ushort.MaxValue)
                throw new InvalidDataException("Invalid H.264 parameter set for MP4.");
        }
        if (stored != null)
        {
            if (bytes.SequenceEqual(stored)) return;
            // A single avc1 sample entry cannot carry a later replacement SPS or PPS.
            if (forMp4)
                throw new InvalidDataException("This MP4 recording requires one fixed H.264 SPS and PPS.");
            if (RefreshConfiguration)
            {
                if (bytes.TrimEnd((byte)0).SequenceEqual(stored.AsSpan().TrimEnd((byte)0))) return;
                // An encoder restart can change the SPS or PPS. Send both before the next picture.
                sentConfiguration = false;
            }
        }
        stored = bytes.ToArray();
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
