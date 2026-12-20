namespace HaishinKit.Codecs;

// Shared H.264 / HEVC start-code parsing.
internal static class AnnexB
{
    internal static AnnexBUnits Enumerate(ReadOnlyMemory<byte> bytes) => new(bytes);

    // Iterate directly over the access unit without a list or an iterator object.
    internal struct AnnexBUnits
    {
        private readonly ReadOnlyMemory<byte> bytes;
        private int offset;
        private int prefix;
        public ReadOnlyMemory<byte> Current { get; private set; }

        internal AnnexBUnits(ReadOnlyMemory<byte> bytes)
        {
            this.bytes = bytes;
            offset = FindStartCode(bytes.Span, 0, out prefix);
        }

        public readonly AnnexBUnits GetEnumerator() => this;

        public bool MoveNext()
        {
            while (offset < bytes.Length)
            {
                int start = offset + prefix;
                offset = FindStartCode(bytes.Span, start, out prefix);
                if (offset <= start) continue;
                Current = bytes.Slice(start, offset - start);
                return true;
            }
            return false;
        }
    }

    internal static int FindStartCode(ReadOnlySpan<byte> bytes, int start, out int prefix)
    {
        for (int index = start; index + 2 < bytes.Length; index++)
        {
            if (bytes[index] != 0 || bytes[index + 1] != 0)
                continue;
            if (bytes[index + 2] == 1)
            {
                prefix = 3;
                return index;
            }
            if (bytes[index + 2] == 0 && index + 3 < bytes.Length && bytes[index + 3] == 1)
            {
                prefix = 4;
                return index;
            }
        }

        prefix = 0;
        return bytes.Length;
    }
}
