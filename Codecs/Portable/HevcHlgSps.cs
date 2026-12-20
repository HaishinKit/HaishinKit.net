namespace HaishinKit.Codecs;

// libde265 1.0.15 maps HLG to unspecified. Check every in-band SPS before
// decoding, including replacements, so untagged pictures cannot be called HLG.
internal static class HevcHlgSps
{
    public static void Validate(ReadOnlySpan<byte> accessUnit, bool requireMain10 = false)
    {
        ReadOnlySpan<byte> prefix = [0, 0, 1];
        bool found = false;
        int start = accessUnit.IndexOf(prefix);
        while (start >= 0)
        {
            accessUnit = accessUnit[(start + prefix.Length)..];
            start = accessUnit.IndexOf(prefix);
            var nal = start < 0 ? accessUnit : accessUnit[..start];
            if (nal.Length < 2 || ((nal[0] >> 1) & 63) != 33) continue;
            found = true;
            if (requireMain10 && (nal.Length < 4 || (nal[3] & 31) != 2))
                throw new NotSupportedException("Expected an HEVC Main10 sequence header.");
            if (!IsHlg(nal[2..]))
                throw new NotSupportedException("Expected limited-range BT.2020 HLG HEVC Main10 4:2:0.");
        }
        if (requireMain10 && !found) throw new InvalidDataException("Missing HEVC Main10 sequence header.");
    }

    // HEVC 7.3.2.2.1 sequence_parameter_set_rbsp, through VUI colour_description.
    private static bool IsHlg(ReadOnlySpan<byte> payload)
    {
        var bits = new Bits(payload);
        bits.Read(4);
        int layers = bits.Read(3);
        bits.Skip(1 + 96); // temporal nesting, general profile_tier_level
        int flags = bits.Read(2 * layers);
        if (layers > 0) bits.Skip(2 * (8 - layers));
        for (int i = layers - 1; i >= 0; i--)
        {
            if ((flags & (2 << (2 * i))) != 0) bits.Skip(88);
            if ((flags & (1 << (2 * i))) != 0) bits.Skip(8);
        }
        bits.Code(); // SPS ID
        if (bits.Code() != 1) return false; // 4:2:0
        bits.SkipCodes(2); // dimensions
        if (bits.Flag()) bits.SkipCodes(4); // conformance window
        if (bits.Code() != 2 || bits.Code() != 2) return false; // 10-bit
        int logPoc = bits.Code(12) + 4;
        bits.SkipCodes(3 * (bits.Flag() ? layers + 1 : 1)); // sub-layer ordering
        bits.SkipCodes(6); // coding and transform block sizes
        if (bits.Flag() && bits.Flag())
        {
            for (int size = 0; size < 4; size++)
            for (int matrix = 0; matrix < (size == 3 ? 2 : 6); matrix++)
            {
                if (!bits.Flag()) bits.Code(); // scaling_list_pred_matrix_id_delta
                else bits.SkipCodes(size == 0 ? 16 : size == 1 ? 64 : 65);
            }
        }
        bits.Skip(2); // AMP, SAO
        if (bits.Flag()) // PCM
        {
            bits.Skip(8);
            bits.SkipCodes(2);
            bits.Skip(1);
        }
        int sets = bits.Code(64);
        int deltas = 0;
        for (int i = 0; i < sets; i++)
        {
            if (i > 0 && bits.Flag()) // predicted from previous short-term reference picture set
            {
                bits.Skip(1);
                bits.Code();
                int count = 0;
                for (int j = 0; j <= deltas; j++)
                    if (bits.Flag() || bits.Flag()) count++;
                deltas = count;
            }
            else
            {
                deltas = bits.Code(16) + bits.Code(16);
                for (int j = 0; j < deltas; j++)
                {
                    bits.Code();
                    bits.Skip(1);
                }
            }
        }
        if (bits.Flag()) bits.Skip(bits.Code(32) * (logPoc + 1)); // long-term references
        bits.Skip(2); // temporal MVP, strong intra smoothing
        if (!bits.Flag()) return false; // VUI missing
        if (bits.Flag() && bits.Read(8) == 255) bits.Skip(32); // extended SAR
        if (bits.Flag()) bits.Skip(1); // overscan
        if (!bits.Flag()) return false; // video signal type missing
        bits.Skip(3);
        return !bits.Flag() && bits.Flag() && bits.Read(8) == 9 &&
            bits.Read(8) == 18 && bits.Read(8) == 9;
    }

    private ref struct Bits(ReadOnlySpan<byte> source)
    {
        private readonly ReadOnlySpan<byte> data = source;
        private int index, remaining, zeroes;
        private byte current;

        public bool Flag() => Read(1) != 0;

        public int Read(int count)
        {
            int value = 0;
            while (count-- > 0)
            {
                if (remaining == 0)
                {
                    if (zeroes == 2 && index < data.Length && data[index] == 3)
                    {
                        zeroes = 0;
                        index++; // emulation prevention
                    }
                    if (index >= data.Length) throw new InvalidDataException("Truncated HEVC SPS.");
                    current = data[index++];
                    zeroes = current == 0 ? zeroes + 1 : 0;
                    remaining = 8;
                }
                value = (value << 1) | ((current >> --remaining) & 1);
            }
            return value;
        }

        public void Skip(int count) => Read(count);

        public int Code(int max = int.MaxValue)
        {
            int zeros = 0;
            while (!Flag())
                if (++zeros > 30) throw new InvalidDataException("Invalid HEVC SPS code.");
            int value = (1 << zeros) - 1 + Read(zeros);
            return value <= max ? value : throw new InvalidDataException("Invalid HEVC SPS field.");
        }

        public void SkipCodes(int count)
        {
            while (count-- > 0) Code();
        }
    }
}
