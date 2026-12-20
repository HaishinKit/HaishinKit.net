using System.Buffers.Binary;
using System.IO;
using System.Text;

namespace HaishinKit.Streaming.Rtmp;

// AMF0 command subset adapted from HaishinKit.swift.
internal static class RtmpAmf0
{
    private const int MaximumMessageBytes = 0xFFFFFF;
    private const int MaximumDepth = 16;

    internal sealed record EcmaArray(Dictionary<string, object?> Properties);

    public static byte[] Encode(params object?[] arguments)
    {
        using var stream = new MemoryStream();
        foreach (object? argument in arguments)
            WriteValue(stream, argument, 0);
        if (stream.Length > MaximumMessageBytes)
            throw new ArgumentException("AMF0 message is too large.");
        return stream.ToArray();
    }

    private static void WriteValue(Stream stream, object? value, int depth)
    {
        if (depth > MaximumDepth)
            throw new ArgumentException("AMF0 nesting limit exceeded. Check for circular references.");
        if (stream.Length >= MaximumMessageBytes)
            throw new ArgumentException("AMF0 message is too large.");
        switch (value)
        {
            case null:
                stream.WriteByte(5);
                break;
            case string text:
                WriteString(stream, text, propertyName: false);
                break;
            case double or float or decimal or byte or sbyte or short or ushort or int or uint or long or ulong:
                stream.WriteByte(0);
                Span<byte> encoded = stackalloc byte[8];
                BinaryPrimitives.WriteDoubleBigEndian(encoded, Convert.ToDouble(value));
                stream.Write(encoded);
                break;
            case bool flag:
                stream.WriteByte(1);
                stream.WriteByte(flag ? (byte)1 : (byte)0);
                break;
            case IReadOnlyList<object?> items:
                stream.WriteByte(10);
                Span<byte> count = stackalloc byte[4];
                BinaryPrimitives.WriteInt32BigEndian(count, items.Count);
                stream.Write(count);
                foreach (object? item in items)
                    WriteValue(stream, item, depth + 1);
                break;
            case EcmaArray map:
                stream.WriteByte(8);
                Span<byte> entries = stackalloc byte[4];
                BinaryPrimitives.WriteInt32BigEndian(entries, map.Properties.Count);
                stream.Write(entries);
                WriteProperties(stream, map.Properties, depth);
                break;
            case IReadOnlyDictionary<string, object?> properties:
                stream.WriteByte(3);
                WriteProperties(stream, properties, depth);
                break;
            default:
                throw new ArgumentException("Unsupported AMF0 command value.");
        }
    }

    private static void WriteProperties(Stream stream, IReadOnlyDictionary<string, object?> properties, int depth)
    {
        foreach (var property in properties)
        {
            WriteString(stream, property.Key, propertyName: true);
            WriteValue(stream, property.Value, depth + 1);
        }
        stream.Write([0, 0, 9]);
    }

    private static void WriteString(Stream stream, string value, bool propertyName)
    {
        int size = Encoding.UTF8.GetByteCount(value);
        if (size > MaximumMessageBytes - stream.Length)
            throw new ArgumentException("AMF0 string is too large.");
        Span<byte> length = stackalloc byte[4];
        if (size > ushort.MaxValue)
        {
            if (propertyName)
                throw new ArgumentException("AMF0 property names must fit in 65535 UTF-8 bytes.");
            stream.WriteByte(12);
            BinaryPrimitives.WriteInt32BigEndian(length, size);
            stream.Write(length);
        }
        else
        {
            if (!propertyName) stream.WriteByte(2);
            BinaryPrimitives.WriteUInt16BigEndian(length, (ushort)size);
            stream.Write(length[..2]);
        }
        stream.Write(Encoding.UTF8.GetBytes(value));
    }

    public static List<object?> Decode(ReadOnlySpan<byte> bytes)
    {
        var values = new List<object?>();
        while (!bytes.IsEmpty)
            values.Add(ReadValue(ref bytes, 0));
        return values;
    }

    internal static object? ReadValue(ref ReadOnlySpan<byte> bytes, int depth = 0)
    {
        if (depth > MaximumDepth)
            throw new InvalidDataException("AMF0 nesting limit exceeded.");
        int marker = Take(ref bytes, 1)[0];
        switch (marker)
        {
            case 0: return BinaryPrimitives.ReadDoubleBigEndian(Take(ref bytes, 8));
            case 1: return Take(ref bytes, 1)[0] != 0;
            case 2: return ReadString(ref bytes);
            case 3:
            case 8:
                if (marker == 8)
                    Take(ref bytes, 4);
                var properties = new Dictionary<string, object?>();
                while (true)
                {
                    string key = ReadString(ref bytes);
                    if (key.Length == 0 && !bytes.IsEmpty && bytes[0] == 9)
                    {
                        Take(ref bytes, 1);
                        return properties;
                    }
                    properties[key] = ReadValue(ref bytes, depth + 1);
                }
            case 5:
            case 6:
                return null;
            case 10:
                uint count = BinaryPrimitives.ReadUInt32BigEndian(Take(ref bytes, 4));
                if (count > bytes.Length)
                    throw new InvalidDataException("Invalid AMF0 array length.");
                var array = new List<object?>();
                for (uint index = 0; index < count; index++)
                    array.Add(ReadValue(ref bytes, depth + 1));
                return array;
            case 12:
                uint length = BinaryPrimitives.ReadUInt32BigEndian(Take(ref bytes, 4));
                if (length > bytes.Length)
                    throw new InvalidDataException("Invalid AMF0 string length.");
                return Encoding.UTF8.GetString(Take(ref bytes, (int)length));
            default:
                throw new InvalidDataException("Unsupported AMF0 command marker.");
        }
    }

    private static string ReadString(ref ReadOnlySpan<byte> bytes)
    {
        int length = BinaryPrimitives.ReadUInt16BigEndian(Take(ref bytes, 2));
        return Encoding.UTF8.GetString(Take(ref bytes, length));
    }

    private static ReadOnlySpan<byte> Take(ref ReadOnlySpan<byte> bytes, int count)
    {
        if (count > bytes.Length)
            throw new InvalidDataException("Truncated AMF0 command.");
        ReadOnlySpan<byte> result = bytes[..count];
        bytes = bytes[count..];
        return result;
    }
}
