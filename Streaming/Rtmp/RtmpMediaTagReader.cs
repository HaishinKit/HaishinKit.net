using System.Buffers.Binary;

namespace HaishinKit.Streaming.Rtmp;

// Deliver selected FLV tags synchronously. The payload borrows the receive buffer
// and its normalized header is only valid for the duration of the callback.
internal sealed class RtmpMediaTagReader(Action<byte, uint, int, ReadOnlySpan<byte>> onPayload,
    Action<byte, int>? countMedia)
{
    internal byte VideoTrackId { get; init; }
    internal byte AudioTrackId { get; init; }
    internal Action<byte, uint, ReadOnlySpan<byte>>? AggregateData { get; init; }
    internal Action<bool, uint, int>? TimestampReceived { get; init; }

    internal void Read(byte type, uint messageTime, Span<byte> data)
    {
        if (type != 22)
        {
            ReadTag(type, messageTime, data);
            return;
        }

        // Aggregate messages carry FLV sub-tags with timestamps relative to the first tag.
        uint? first = null;
        while (!data.IsEmpty)
        {
            if (data.Length < 15)
                throw new InvalidDataException("Incomplete RTMP aggregate tag.");
            int size = RtmpChunks.Read24(data[1..]);
            if (size > data.Length - 15 || BinaryPrimitives.ReadUInt32BigEndian(data[(11 + size)..]) != 11 + size)
                throw new InvalidDataException("Invalid RTMP aggregate tag.");
            uint stamp = (uint)RtmpChunks.Read24(data[4..]) | (uint)data[7] << 24;
            first ??= stamp;
            uint timestamp = unchecked(messageTime + stamp - first.Value);
            if (data[0] is 18 or 15)
                AggregateData?.Invoke(data[0], timestamp, data.Slice(11, size));
            else
                ReadTag(data[0], timestamp, data.Slice(11, size));
            data = data[(15 + size)..];
        }
    }

    private void ReadTag(byte type, uint stamp, Span<byte> data)
    {
        countMedia?.Invoke(type, data.Length);
        byte selected = type == 9 ? VideoTrackId : AudioTrackId;
        if (data.IsEmpty || !(type == 8 && data[0] >> 4 == 9 || type == 9 && (data[0] & 0x80) != 0))
        {
            if (selected == 0) onPayload(type, stamp, 0, data);
            return;
        }

        int? nanos = null;
        int cursor = (data[0] & 15) == 7 ? RtmpModEx.Read(data, out nanos) : 0;
        int multitrack = type == 9 ? RtmpMultitrack.Video : RtmpMultitrack.Audio;
        if ((data[cursor] & 15) == multitrack)
        {
            ReadTracks(type, stamp, nanos, data[0], data[cursor..], selected, multitrack);
            return;
        }

        if (selected != 0) return;
        if (nanos.HasValue)
            TimestampReceived?.Invoke(type == 9, stamp, nanos.Value);
        // Remove the ModEx prefix for synchronous decoding, then restore the wire data.
        byte control = data[cursor];
        data[cursor] = (byte)((data[0] & 0xf0) | (control & 15));
        try { onPayload(type, stamp, nanos ?? 0, data[cursor..]); }
        finally { data[cursor] = control; }
    }

    private void ReadTracks(byte type, uint stamp, int? nanos, byte outer, Span<byte> data, byte selected, int multitrack)
    {
        if (data.Length < 7)
            throw new InvalidDataException("Incomplete RTMP multitrack header.");
        int mode = data[1] >> 4;
        int packet = data[1] & 15;
        if (mode > 2 || packet == multitrack || packet == 7)
            throw new InvalidDataException("Invalid RTMP multitrack mode or nested packet type.");

        // OneTrack and ManyTracks share one FourCC. ManyTracksManyCodecs repeats
        // the FourCC before each track ID. Only OneTrack omits the 24-bit size.
        uint codec = BinaryPrimitives.ReadUInt32BigEndian(data[2..]);
        int cursor = mode == 2 ? 2 : 6;
        Span<byte> original = stackalloc byte[5];
        do
        {
            if (mode == 2)
            {
                if (data.Length - cursor < 4)
                    throw new InvalidDataException("Incomplete RTMP track FourCC.");
                codec = BinaryPrimitives.ReadUInt32BigEndian(data[cursor..]);
                cursor += 4;
            }
            if (data.Length - cursor < (mode == 0 ? 1 : 4))
                throw new InvalidDataException("Incomplete RTMP track header.");
            byte id = data[cursor++];
            int size = data.Length - cursor;
            if (mode != 0)
            {
                size = RtmpChunks.Read24(data[cursor..]);
                cursor += 3;
                if (size > data.Length - cursor)
                    throw new InvalidDataException("Incomplete RTMP track payload.");
            }
            if (id == selected)
            {
                if (nanos.HasValue) TimestampReceived?.Invoke(type == 9, stamp, nanos.Value);
                // Reuse the five bytes immediately before the payload for the
                // ordinary enhanced tag header. Never copy the compressed picture.
                Span<byte> tag = data.Slice(cursor - 5, 5 + size);
                tag[..5].CopyTo(original);
                tag[0] = (byte)((outer & 0xf0) | packet);
                BinaryPrimitives.WriteUInt32BigEndian(tag[1..], codec);
                try { onPayload(type, stamp, nanos ?? 0, tag); }
                finally { original.CopyTo(tag); }
            }
            cursor += size;
        } while (cursor < data.Length);
    }
}
