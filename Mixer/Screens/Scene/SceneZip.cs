using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;

namespace HaishinKit.Mixer.Screens.Scene;

internal static class SceneZip
{
    private const uint LocalHeader = 0x04034B50;
    private const uint DirectoryHeader = 0x02014B50;
    private const uint DirectoryEnd = 0x06054B50;
    private const uint DataDescriptor = 0x08074B50;
    private const int LocalHeaderLength = 30;
    private const int DirectoryHeaderLength = 46;
    private const int DirectoryEndLength = 22;
    private const int MaximumEntries = SceneFile.MaximumResourceCount + 4;
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly uint[] CrcTable = MakeCrcTable();

    // Inspect the complete directory and local headers before inflating untrusted input.
    public static List<Entry> ReadDirectory(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length > SceneFile.MaximumArchiveBytes)
            throw new InvalidDataException("The scene archive exceeds the size limit.");
        int end = FindDirectoryEnd(bytes);
        int entries = UInt16(bytes, end + 10);
        int directory = Size(bytes, end + 16);
        if (entries > MaximumEntries || UInt16(bytes, end + 4) != 0 || UInt16(bytes, end + 6) != 0 ||
            UInt16(bytes, end + 8) != entries || (long)directory + Size(bytes, end + 12) != end)
            throw InvalidZip();

        var names = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<Entry>(entries);
        int cursor = directory;
        for (int index = 0; index < entries; ++index)
        {
            if (cursor > end - DirectoryHeaderLength || UInt32(bytes, cursor) != DirectoryHeader)
                throw InvalidZip();
            int flags = UInt16(bytes, cursor + 8);
            int method = UInt16(bytes, cursor + 10);
            uint crc = UInt32(bytes, cursor + 16);
            int packed = Size(bytes, cursor + 20);
            int size = Size(bytes, cursor + 24);
            int nameLength = UInt16(bytes, cursor + 28);
            int next = cursor + DirectoryHeaderLength + nameLength + UInt16(bytes, cursor + 30) + UInt16(bytes, cursor + 32);
            int local = Size(bytes, cursor + 42);
            // Only normal stored or DEFLATE entries are portable. A symlink must never stand in for resource data.
            if (next > end || (flags & 0x2041) != 0 || method is not (0 or 8) || (method == 8 && packed < 2) || UInt16(bytes, cursor + 34) != 0 ||
                ((UInt32(bytes, cursor + 38) >> 16) & 0xF000) == 0xA000 || (method == 0 && packed != size) ||
                local > directory - LocalHeaderLength || UInt32(bytes, local) != LocalHeader ||
                UInt16(bytes, local + 6) != flags || UInt16(bytes, local + 8) != method || UInt16(bytes, local + 26) != nameLength)
                throw InvalidZip();

            var nameBytes = bytes.Slice(cursor + DirectoryHeaderLength, nameLength);
            int data = local + LocalHeaderLength + nameLength + UInt16(bytes, local + 28);
            if ((long)data + packed > directory || !bytes.Slice(local + LocalHeaderLength, nameLength).SequenceEqual(nameBytes))
                throw InvalidZip();
            int localEnd = data + packed;
            if ((flags & 8) != 0)
            {
                if (localEnd <= directory - 16 && UInt32(bytes, localEnd) == DataDescriptor &&
                    MatchesDescriptor(bytes, localEnd + 4, crc, packed, size))
                    localEnd += 16;
                else if (localEnd <= directory - 12 && MatchesDescriptor(bytes, localEnd, crc, packed, size))
                    localEnd += 12;
                else
                    throw InvalidZip();
            }
            else if (!MatchesDescriptor(bytes, local + 14, crc, packed, size))
            {
                throw InvalidZip();
            }

            string name;
            try { name = StrictUtf8.GetString(nameBytes); }
            catch (DecoderFallbackException exception)
            {
                throw new InvalidDataException("The scene archive contains a non-UTF-8 name.", exception);
            }
            if (!names.Add(name))
                throw new InvalidDataException("The scene archive contains duplicate entries.");
            result.Add(new(name, method, crc, data, packed, size, local, localEnd));
            cursor = next;
        }
        if (cursor != end)
            throw InvalidZip();

        int nextLocal = 0;
        foreach (var entry in result.OrderBy(entry => entry.LocalHeaderOffset))
        {
            if (entry.LocalHeaderOffset != nextLocal)
                throw InvalidZip();
            nextLocal = entry.LocalEnd;
        }
        if (nextLocal != directory)
            throw InvalidZip();
        return result;
    }

    public static bool IsValidResourceNameEncoding(string name, int prefixLength)
    {
        try { return StrictUtf8.GetByteCount(name) <= ushort.MaxValue - prefixLength; }
        catch (EncoderFallbackException) { return false; }
    }

    private static bool MatchesDescriptor(ReadOnlySpan<byte> data, int offset, uint crc, int packed, int size) =>
        UInt32(data, offset) == crc && UInt32(data, offset + 4) == packed && UInt32(data, offset + 8) == size;

    private static int FindDirectoryEnd(ReadOnlySpan<byte> bytes)
    {
        int last = bytes.Length - DirectoryEndLength;
        for (int offset = last; offset >= Math.Max(0, last - ushort.MaxValue); --offset)
        {
            if (UInt32(bytes, offset) == DirectoryEnd && offset + DirectoryEndLength + UInt16(bytes, offset + 20) == bytes.Length)
                return offset;
        }
        throw InvalidZip();
    }

    private static uint[] MakeCrcTable()
    {
        var table = new uint[256];
        for (uint value = 0; value < table.Length; ++value)
        {
            uint crc = value;
            for (int bit = 0; bit < 8; ++bit)
                crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0u : 0xEDB88320u);
            table[value] = crc;
        }
        return table;
    }

    internal static uint ComputeCrc(ReadOnlySpan<byte> bytes)
    {
        uint crc = uint.MaxValue;
        foreach (byte value in bytes)
            crc = CrcTable[(byte)(crc ^ value)] ^ (crc >> 8);
        return ~crc;
    }

    private static ushort UInt16(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(data[offset..]);

    private static uint UInt32(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);

    private static int Size(ReadOnlySpan<byte> data, int offset)
    {
        uint value = UInt32(data, offset);
        return value <= int.MaxValue ? (int)value : throw InvalidZip();
    }

    private static InvalidDataException InvalidZip() => new("The scene ZIP directory or entry is invalid.");

    internal readonly record struct Entry(string Name, int Method, uint Crc, int Data, int PackedSize, int Size,
        int LocalHeaderOffset, int LocalEnd)
    {
        public byte[] Extract(ReadOnlyMemory<byte> bytes, int limit)
        {
            if (Size > limit)
                throw new InvalidDataException("The scene ZIP entry exceeds the size limit.");
            ReadOnlyMemory<byte> packed = bytes.Slice(Data, PackedSize);
            byte[] output;
            if (Method == 0)
            {
                output = packed.ToArray();
            }
            else
            {
                output = new byte[Size];
                using var source = MemoryMarshal.TryGetArray(packed, out ArraySegment<byte> segment) && segment.Array is { } data
                    ? new MemoryStream(data, segment.Offset, segment.Count, writable: false)
                    : new MemoryStream(packed.ToArray(), writable: false);
                using var inflater = new DeflateStream(source, CompressionMode.Decompress);
                try { inflater.ReadExactly(output); }
                catch (EndOfStreamException) { throw InvalidZip(); }
                if (inflater.ReadByte() != -1)
                    throw InvalidZip();
            }
            if (ComputeCrc(output) != Crc)
                throw new InvalidDataException("The scene ZIP entry checksum is invalid.");
            return output;
        }
    }
}
