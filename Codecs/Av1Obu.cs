using System.Buffers;
using HaishinKit.Codecs;

#if HK_RTMP
namespace HaishinKit.Streaming.Rtmp;
#else
namespace HaishinKit.Codecs;
#endif

// Low-overhead AV1. The RTMP provider also builds this source so its parser
// can run with a base assembly that only supplies ReadObuSize.
internal static class Av1Obu
{
    internal static int Length(ReadOnlySpan<byte> data)
    {
        int header = (data[0] & 4) == 0 ? 1 : 2;
        if ((data[0] & 0x83) != 2 || data.Length <= header)
            throw new InvalidDataException("Invalid AV1 OBU header.");
        var payload = data[header..];
        int size = Av1Configuration.ReadObuSize(ref payload);
        if (size > payload.Length) throw new InvalidDataException("Truncated AV1 OBU.");
        return data.Length - payload.Length + size;
    }

    // Only known, sized sequence headers, temporal delimiters, metadata and
    // padding qualify. Leave other payloads to the selected decoder.
    internal static bool IsAuxiliary(ReadOnlySpan<byte> data)
    {
        while (!data.IsEmpty)
        {
            byte header = data[0];
            if ((header & 0x83) != 2 || ((header >> 3) & 15) is not (1 or 2 or 5 or 15)) return false;
            data = data[Length(data)..];
        }
        return true;
    }

    internal static void Append(ref ArrayBufferWriter<byte>? prefix, ReadOnlySpan<byte> data)
    {
        if (data.Length > ushort.MaxValue - (prefix?.WrittenCount ?? 0))
            throw new InvalidDataException("Too much AV1 data before a picture.");
        (prefix ??= new()).Write(data);
    }
}
