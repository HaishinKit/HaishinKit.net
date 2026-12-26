using System.Runtime.InteropServices;
using HaishinKit.Streaming.Rtmp;

internal static class PlaybackChunkCheck
{
    public static void Run()
    {
        CheckInterleaving();
        CheckTruncation();
        CheckLimits(8, 16 * 1024);
        CheckLimits(9, 256 * 1024);
        CheckAllocations();
    }

    private static void CheckTruncation()
    {
        using var wire = new MemoryStream([
            6, 0, 0, 1, 0, 0, 3, 9, 1, 0, 0, 0, 1, 2, 3,
            0xc6, 4, 5
        ]);
        var reader = new RtmpChunks(wire);
        _ = reader.ReadPlaybackAsync(default).Result;
        try
        {
            _ = reader.ReadPlaybackAsync(default).Result;
            throw new InvalidDataException("Truncated video reused the end of the previous message.");
        }
        catch (EndOfStreamException) { }
    }

    private static void CheckInterleaving()
    {
        // Four-byte chunks. Interleave two video CSIDs and audio, abort a
        // partial message, then reuse its compressed header with format 3.
        using var wire = new MemoryStream([
            6, 0, 0, 10, 0, 0, 7, 9, 1, 0, 0, 0, 1, 2, 3, 4,
            7, 0, 0, 20, 0, 0, 3, 9, 2, 0, 0, 0, 8, 9, 10,
            4, 0, 0, 30, 0, 0, 2, 8, 1, 0, 0, 0, 11, 12,
            0xc6, 5, 6, 7,
            0x86, 0, 0, 1, 21, 22, 23, 24,
            2, 0, 0, 0, 0, 0, 4, 2, 0, 0, 0, 0, 0, 0, 0, 6,
            0xc6, 31, 32, 33, 34, 0xc6, 35, 36, 37,
            // Start with playback, finish with the owning reader.
            0x46, 0, 0, 2, 0, 0, 5, 9, 41, 42, 43, 44,
            0xc4, 13, 14,
            0xc6, 45,
            0xc6, 51, 52, 53, 54, 0xc6, 55,
            0xc6, 61, 62, 63, 64, 0xc6, 65,
            // An interrupted CSID without Abort is still invalid.
            0xc6, 71, 72, 73, 74, 0x86, 0, 0, 1
        ]);
        var reader = new RtmpChunks(wire);
        reader.SetReceiveSize(4);
        byte[] Expect(byte type, uint stream, uint stamp, ReadOnlySpan<byte> bytes)
        {
            var message = reader.ReadPlaybackAsync(default).Result;
            if (message.Type != type || message.StreamId != stream || message.Timestamp != stamp ||
                !message.Payload.Span.SequenceEqual(bytes))
                throw new InvalidDataException("Corrupt interleaved RTMP message.");
            return Storage(message.Payload);
        }

        Expect(9, 2, 20, [8, 9, 10]);
        Expect(8, 1, 30, [11, 12]);
        byte[] video = Expect(9, 1, 10, [1, 2, 3, 4, 5, 6, 7]);
        Expect(2, 0, 0, [0, 0, 0, 6]);
        reader.Abort(6);
        if (video != Expect(9, 1, 12, [31, 32, 33, 34, 35, 36, 37]))
            throw new InvalidDataException("Abort did not release the playback slot.");
        Expect(8, 1, 60, [13, 14]);
        var first = reader.ReadAsync(default).GetAwaiter().GetResult();
        var second = reader.ReadAsync(default).GetAwaiter().GetResult();
        Expect(9, 1, 18, [61, 62, 63, 64, 65]);
        if (first.Payload is not [41, 42, 43, 44, 45] || second.Payload is not [51, 52, 53, 54, 55])
            throw new InvalidDataException("A queued RTMP payload changed on a later read.");
        try
        {
            _ = reader.ReadPlaybackAsync(default).Result;
            throw new IOException("Accepted an interrupted RTMP message.");
        }
        catch (InvalidDataException) { }
    }

    private static void CheckLimits(byte type, int limit)
    {
        using var wire = new MemoryStream();
        var writer = new RtmpChunks(wire);
        foreach (int length in new[] { limit, limit + 1, 3 })
            writer.WriteAsync(4, type, 1, 0, new byte[length], default).GetAwaiter().GetResult();
        wire.Position = 0;
        var reader = new RtmpChunks(wire);
        byte[] initial = Storage(reader.ReadPlaybackAsync(default).Result.Payload);
        var large = reader.ReadPlaybackAsync(default).Result;
        if (large.Payload.Length != limit + 1 || Storage(large.Payload).Length != limit + 1)
            throw new InvalidDataException("Oversized RTMP payload did not use exact-length storage.");
        var small = reader.ReadPlaybackAsync(default).Result;
        if (initial.Length != limit || small.Payload.Length != 3 || Storage(small.Payload) != initial)
            throw new InvalidDataException("Oversized RTMP payload replaced the bounded playback buffer.");
    }

    private static byte[] Storage(ReadOnlyMemory<byte> data) =>
        MemoryMarshal.TryGetArray(data, out var segment) ? segment.Array! : throw new InvalidDataException();

    private static void CheckAllocations()
    {
        using var wire = new MemoryStream();
        var writer = new RtmpChunks(wire);
        writer.SetSendSizeAsync(4096, default).GetAwaiter().GetResult();
        long start = wire.Position;
        (byte Type, int Length)[] pattern = [(9, 98305), (8, 173), (9, 0), (8, 3), (22, 17)];
        foreach (var (type, length) in pattern)
            writer.WriteAsync(4, type, 1, 0x1000000, new byte[length], default).GetAwaiter().GetResult();
        var reader = new RtmpChunks(wire);
        reader.SetReceiveSize(4096);
        void ReadBatch()
        {
            wire.Position = start;
            foreach (var (type, length) in pattern)
            {
                var message = reader.ReadPlaybackAsync(default).Result;
                if (message.Type != type || message.Timestamp != 0x1000000 || message.Payload.Length != length)
                    throw new InvalidDataException("Invalid playback chunk length or timestamp.");
            }
        }
        for (int i = 0; i < 32; ++i) ReadBatch();
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 200; ++i) ReadBatch();
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Console.WriteLine($"RTMP playback chunk reader: {bytes} managed bytes for 1000 synchronous messages.");
        if (bytes != 0) throw new IOException("Steady-state RTMP playback chunk allocation.");
    }
}
