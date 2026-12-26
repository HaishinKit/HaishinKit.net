using HaishinKit.Codecs;

namespace HaishinKit.Playback;

// One cache per receiving track. WHEP waits on join, MPEG-TS only after an interruption.
internal sealed class AvcRecovery
{
    private AvcParameterSets parameters;
    private bool untimedParameters;

    internal ReadOnlySpan<byte> Prepare(ReadOnlySpan<byte> data, bool requireIdr, bool timed = true)
    {
        // A missing start code can hide a dependent slice before a later IDR.
        if (requireIdr && data[..AnnexB.FindStartCode(data, 0, out _)].ContainsAnyExcept((byte)0)) return default;

        // Only sets preceding the first picture can configure it. Keep a copy even
        // during normal playback as an explicit decoder can lose both on Reset.
        var unit = parameters.Observe(data, validate: true);
        if (!timed)
        {
            untimedParameters |= unit.HasParameters;
            return default;
        }
        if (unit.FirstSlice == 0) return requireIdr ? default : data;
        if (!requireIdr && !untimedParameters) return data;
        if (requireIdr && (unit.Invalid || !parameters.HasBoth || !IsIdrPicture(data, unit.FirstSlice)))
            return default;

        untimedParameters = false;
        return parameters.Restore(data, unit);
    }

    private static bool IsIdrPicture(ReadOnlySpan<byte> data, int nal)
    {
        // A later slice cannot repair a dependent, forbidden or empty one.
        while (nal < data.Length)
        {
            int type = data[nal] & 31;
            // Some decoders configure from the last sets anywhere in the buffer.
            if (type is 7 or 8) return false;
            bool slice = type is >= 1 and <= 5;
            if (slice && (data[nal] & 0x9f) != 5) return false;
            int next = AnnexB.FindStartCode(data, nal, out int prefix);
            if (data[nal..next].TrimEnd((byte)0).Length < (slice ? 2 : 1)) return false;
            if (prefix == 0) return true;
            nal = next + prefix;
        }
        return false; // Start code at the end without a NAL unit.
    }
}
