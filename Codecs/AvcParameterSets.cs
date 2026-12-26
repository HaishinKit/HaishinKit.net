#if HK_OPENH264
namespace HaishinKit.Codecs.OpenH264;
#else
namespace HaishinKit.Codecs;
#endif

// One cache per decoder or receiving track. OpenH264 also links this source
// so it needs only the existing AnnexB parser from an older core assembly.
internal struct AvcParameterSets
{
    private const int MaxParameterBytes = 64 * 1024;
    private byte[]? sps, pps;

    internal readonly bool HasAny => sps != null || pps != null;
    internal readonly bool HasBoth => sps != null && pps != null;

    // A parameter can be present in this access unit even if too large to retain.
    internal readonly bool HasBothFor(AccessUnit unit) =>
        (unit.AfterSps != 0 || sps != null) && (unit.HasPps || pps != null);

    internal struct AccessUnit
    {
        internal int AfterAud, AfterSps, FirstSlice;
        internal bool HasPps, HasIdr, Invalid;
        internal readonly bool HasParameters => AfterSps != 0 || HasPps;
    }

    // Most consumers stop at the first slice. OpenH264 historically observes
    // the entire input. Only the playback layer validates parameter contents.
    internal AccessUnit Observe(ReadOnlySpan<byte> data, bool validate = false, bool scanToEnd = false)
    {
        var unit = new AccessUnit();
        int start = AnnexB.FindStartCode(data, 0, out int prefix);
        int first = start;
        while (start + prefix < data.Length)
        {
            int nal = start + prefix;
            int type = data[nal] & 31;
            if (type is >= 1 and <= 5)
            {
                if (unit.FirstSlice == 0) unit.FirstSlice = nal;
                unit.HasIdr |= type == 5;
                if (!scanToEnd) break;
            }

            // Start at nal so adjacent start codes cannot hide a slice.
            int next = AnnexB.FindStartCode(data, nal, out int nextPrefix);
            if (type is 7 or 8)
            {
                ref var cached = ref (type == 7 ? ref sps : ref pps);
                var parameter = data[start..next];
                // Count the original start code and padding against the cache limit.
                if (parameter.Length > MaxParameterBytes || validate && ((data[nal] & 0x80) != 0 ||
                    data[nal..next].TrimEnd((byte)0).Length < (type == 7 ? 5 : 2)))
                {
                    cached = null;
                    unit.Invalid = true;
                }
                else if (!parameter.SequenceEqual(cached))
                    cached = parameter.ToArray();
                if (type == 7) unit.AfterSps = next;
                else unit.HasPps = true;
            }
            else if (type == 9 && start == first) unit.AfterAud = next;
            else if (validate && data[nal..next].TrimEnd((byte)0).IsEmpty) unit.Invalid = true;
            start = next;
            prefix = nextPrefix;
        }
        return unit;
    }

    internal readonly ReadOnlySpan<byte> Restore(ReadOnlySpan<byte> data, AccessUnit unit)
    {
        ReadOnlySpan<byte> missingSps = unit.AfterSps == 0 ? sps : null;
        ReadOnlySpan<byte> missingPps = unit.HasPps ? null : pps;
        if (missingSps.IsEmpty && missingPps.IsEmpty) return data;
        int insert = unit.AfterSps == 0 ? unit.AfterAud : unit.AfterSps;
        return (byte[])[.. data[..insert], .. missingSps, .. missingPps, .. data[insert..]];
    }
}
