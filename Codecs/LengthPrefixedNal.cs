#if HK_RTMP
namespace HaishinKit.Streaming.Rtmp;
#else
namespace HaishinKit.Codecs;
#endif

// Link this source into RTMP so the provider can still load with an older core assembly.
internal static class LengthPrefixedNal
{
    // Return the original unit for codec-specific checks, without the length or start code.
    internal static ReadOnlySpan<byte> Append(MemoryStream annexB, ref ReadOnlySpan<byte> data,
        int lengthSize, int maxBytes = int.MaxValue)
    {
        if (lengthSize is < 1 or > 4 || data.Length < lengthSize)
            throw new InvalidDataException("Incomplete video NAL length.");
        uint length = 0;
        foreach (byte value in data[..lengthSize])
            length = (length << 8) | value;
        data = data[lengthSize..];
        if (length == 0 || length > data.Length)
            throw new InvalidDataException("Invalid video NAL length.");
        if (annexB.Length + 4 + length > maxBytes)
            throw new InvalidDataException("Video access unit exceeds the size limit.");
        var unit = data[..(int)length];
        annexB.Write([0, 0, 0, 1]);
        annexB.Write(unit);
        data = data[unit.Length..];
        return unit;
    }

    internal static (int LengthSize, byte[] ParameterSets) ReadAvcConfiguration(ReadOnlySpan<byte> data,
        bool requireValidSets, int maxBytes = int.MaxValue)
    {
        if (data.Length < 7 || data[0] != 1)
            throw new InvalidDataException("Invalid AVC decoder configuration.");
        int lengthSize = (data[4] & 3) + 1;
        data = data[5..];
        using var annexB = new MemoryStream();
        for (int group = 0; group < 2; group++)
        {
            if (data.IsEmpty)
                throw new InvalidDataException("Missing AVC picture parameter sets.");
            int count = data[0] & (group == 0 ? 31 : 255);
            data = data[1..];
            if (requireValidSets && count == 0)
                throw new InvalidDataException("AVC configuration requires both SPS and PPS.");
            for (int i = 0; i < count; i++)
            {
                // avcC always uses two-byte lengths, independently of the sample framing.
                var unit = Append(annexB, ref data, 2, maxBytes);
                // File playback leaves SPS/PPS content to the decoder. RTMP needs both
                // sets validated before a sequence header can replace its active configuration.
                if (!requireValidSets) continue;
                if (unit.Length < (group == 0 ? 5 : 2))
                    throw new InvalidDataException("Incomplete AVC parameter set.");
                // Check forbidden_zero_bit and nal_unit_type (SPS 7, PPS 8).
                if ((unit[0] & 0x9f) != 7 + group)
                    throw new InvalidDataException("Invalid AVC parameter set type.");
            }
        }
        return (lengthSize, annexB.ToArray());
    }
}
