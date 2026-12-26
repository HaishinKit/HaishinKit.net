using System.Buffers.Binary;
using System.IO;
using System.Numerics;

namespace HaishinKit.Streaming.Rtmp;

// Chunk framing and control message reassembly adapted from HaishinKit.swift.
internal sealed class RtmpChunks
{
    internal sealed class StreamClosedException() : InvalidOperationException("The RTMP stream has closed.");
    private const int ExtendedTimestamp = 0xFFFFFF;
    private const int MaximumServerMessage = 1024 * 1024;
    private readonly Dictionary<int, IncomingChunk> incoming = new();
    private readonly byte[] outputHeader = new byte[16]; // Protected by writeLock through the final chunk.
    private readonly byte[] inputHeader = new byte[12];
    private readonly SemaphoreSlim writeLock = new(1);
    private PlaybackBuffer? audioBuffer, videoBuffer;
    private int receiveSize = 128;
    private int sendSize = 128;

    private readonly Stream transport;
    private readonly RtmpTransportTraffic traffic;
    private readonly TimeSpan? writeTimeout;
    public long BytesReceived => traffic.BytesReceived;

    public RtmpChunks(Stream transport, RtmpTransportTraffic? traffic = null, TimeSpan? writeTimeout = null)
    {
        this.transport = transport;
        this.writeTimeout = writeTimeout;
        this.traffic = traffic ?? new RtmpTransportTraffic();
        this.traffic.Start();
    }

    internal sealed record Message(byte Type, uint StreamId, uint Timestamp, byte[] Payload);

    // Only RtmpInput consumes a message before the next read. Queued messages always own their arrays.
    internal readonly record struct PlaybackMessage(byte Type, uint StreamId, uint Timestamp, Memory<byte> Payload);

    private sealed class PlaybackBuffer
    {
        public byte[] Bytes = [];
        public bool InUse;
    }

    private sealed class IncomingChunk
    {
        public bool Extended;
        public uint Timestamp;
        public uint Delta;
        public int Length;
        public byte Type;
        public uint StreamId;
        public byte[]? Payload;
        public PlaybackBuffer? Borrowed;
        public int Offset;

        public void ClearPayload()
        {
            if (Borrowed != null) Borrowed.InUse = false;
            Borrowed = null;
            Payload = null;
        }
    }

    public void SetReceiveSize(uint size)
    {
        if (size == 0 || size > int.MaxValue)
            throw new InvalidDataException("Invalid RTMP chunk size.");
        receiveSize = (int)size;
    }

    public void Abort(uint chunkId)
    {
        if (chunkId <= int.MaxValue && incoming.TryGetValue((int)chunkId, out var chunk))
            chunk.ClearPayload();
    }

    public async Task SetSendSizeAsync(int size, CancellationToken cancellation)
    {
        byte[] payload = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(payload, size);
        await WriteAsync(2, 1, 0, 0, payload, cancellation);
        sendSize = size;
    }

    public Task<Message> ReadAsync(CancellationToken cancellation) =>
        ReadMessageAsync(cancellation, playback: false, static chunk =>
            // An interleaved message may have started during a playback read.
            new Message(chunk.Type, chunk.StreamId, chunk.Timestamp,
                chunk.Borrowed == null ? chunk.Payload! : chunk.Payload![..chunk.Length])).AsTask();

    // Payload is valid only until the next read on this connection.
    internal ValueTask<PlaybackMessage> ReadPlaybackAsync(CancellationToken cancellation) =>
        ReadMessageAsync(cancellation, playback: true, static chunk =>
            new PlaybackMessage(chunk.Type, chunk.StreamId, chunk.Timestamp, chunk.Payload.AsMemory(0, chunk.Length)));

    private byte[] StartPlaybackPayload(IncomingChunk chunk)
    {
        // Bound storage per connection, not per CSID. Another CSID can overlap
        // a partial message of the same kind and must then use its own array.
        var slot = chunk.Type switch
        {
            8 when chunk.Length <= 16 * 1024 => audioBuffer ??= new(),
            9 or 22 when chunk.Length <= 256 * 1024 => videoBuffer ??= new(),
            _ => null
        };
        if (slot == null || slot.InUse) return new byte[chunk.Length];
        if (slot.Bytes.Length < chunk.Length)
            slot.Bytes = new byte[BitOperations.RoundUpToPowerOf2((uint)chunk.Length)];
        slot.InUse = true;
        chunk.Borrowed = slot;
        return slot.Bytes;
    }

    private async ValueTask<T> ReadMessageAsync<T>(CancellationToken cancellation, bool playback, Func<IncomingChunk, T> finish)
    {
        while (true)
        {
            await ReadBytesAsync(inputHeader.AsMemory(0, 1), cancellation);
            int format = inputHeader[0] >> 6;
            int id = inputHeader[0] & 0x3f;
            if (id <= 1)
            {
                int extra = id + 1;
                await ReadBytesAsync(inputHeader.AsMemory(0, extra), cancellation);
                id = 64 + inputHeader[0] + (extra == 2 ? inputHeader[1] << 8 : 0);
            }

            if (!incoming.TryGetValue(id, out var chunk))
            {
                if (format != 0 || incoming.Count >= 64)
                    throw new InvalidDataException("Invalid RTMP chunk stream.");
                incoming[id] = chunk = new IncomingChunk();
            }

            uint time = 0;
            if (format != 3)
            {
                if (chunk.Payload is not null)
                    throw new InvalidDataException("RTMP message was interrupted.");
                int length = format switch { 0 => 11, 1 => 7, _ => 3 };
                await ReadBytesAsync(inputHeader.AsMemory(0, length), cancellation);
                time = (uint)Read24(inputHeader);
                chunk.Extended = time == ExtendedTimestamp;
                if (format < 2)
                {
                    chunk.Length = Read24(inputHeader.AsSpan(3));
                    chunk.Type = inputHeader[6];
                }
                if (format == 0)
                    chunk.StreamId = BinaryPrimitives.ReadUInt32LittleEndian(inputHeader.AsSpan(7));
            }

            if (chunk.Extended)
            {
                await ReadBytesAsync(inputHeader.AsMemory(0, 4), cancellation);
                time = BinaryPrimitives.ReadUInt32BigEndian(inputHeader);
            }

            if (chunk.Payload is null)
            {
                if (format != 3)
                    chunk.Delta = time;
                chunk.Timestamp = format == 0 ? time : unchecked(chunk.Timestamp + chunk.Delta);
                if (chunk.Length > MaximumServerMessage)
                    throw new InvalidDataException("RTMP server message is too large.");
                chunk.Payload = playback ? StartPlaybackPayload(chunk) : new byte[chunk.Length];
                chunk.Offset = 0;
            }
            int count = Math.Min(receiveSize, chunk.Length - chunk.Offset);
            await ReadBytesAsync(chunk.Payload.AsMemory(chunk.Offset, count), cancellation);
            chunk.Offset += count;
            if (chunk.Offset == chunk.Length)
            {
                var message = finish(chunk);
                chunk.ClearPayload();
                return message;
            }
        }
    }

    private async ValueTask ReadBytesAsync(Memory<byte> bytes, CancellationToken cancellation)
    {
        while (!bytes.IsEmpty)
        {
            int read = await transport.ReadAsync(bytes, cancellation).ConfigureAwait(false);
            if (read == 0)
                throw new EndOfStreamException();
            traffic.AddReceived(read);
            bytes = bytes[read..];
        }
    }

    public async Task WriteAsync(byte chunkId, byte type, uint streamId, uint timestamp,
        ReadOnlyMemory<byte> payload, CancellationToken cancellation, CancellationToken? queueCancellation = null,
        Func<bool>? canWrite = null, bool abortOnSendCancellation = false)
    {
        if (payload.Length > ExtendedTimestamp)
            throw new InvalidDataException("RTMP message is too large.");
        var admission = queueCancellation ?? cancellation;
        await writeLock.WaitAsync(admission).ConfigureAwait(false);
        using var send = abortOnSendCancellation ? CancellationTokenSource.CreateLinkedTokenSource(cancellation, admission) : null;
        CancellationToken wireCancellation = send?.Token ?? cancellation;
        using var timeout = writeTimeout is null ? null : CancellationTokenSource.CreateLinkedTokenSource(wireCancellation);
        bool writing = false;
        try
        {
            admission.ThrowIfCancellationRequested();
            if (canWrite is not null && !canWrite())
                throw new StreamClosedException();
            if (timeout is not null)
            {
                timeout.CancelAfter(writeTimeout!.Value);
                wireCancellation = timeout.Token;
            }
            byte[] header = outputHeader;
            bool extended = timestamp >= ExtendedTimestamp;
            header[0] = chunkId;
            Write24(header.AsSpan(1), extended ? ExtendedTimestamp : (int)timestamp);
            Write24(header.AsSpan(4), payload.Length);
            header[7] = type;
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8), streamId);
            if (extended)
                BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(12), timestamp);

            wireCancellation.ThrowIfCancellationRequested();
            writing = true;
            await WriteBytesAsync(header.AsMemory(0, extended ? 16 : 12), wireCancellation);
            int first = Math.Min(payload.Length, sendSize);
            await WriteBytesAsync(payload[..first], wireCancellation);
            header[0] = (byte)(0xc0 | chunkId);
            if (extended)
                BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(1), timestamp);
            for (int offset = first; offset < payload.Length; offset += sendSize)
            {
                await WriteBytesAsync(header.AsMemory(0, extended ? 5 : 1), wireCancellation);
                await WriteBytesAsync(payload.Slice(offset, Math.Min(sendSize, payload.Length - offset)), wireCancellation);
            }
        }
        catch (OperationCanceledException error) when (writing && !cancellation.IsCancellationRequested &&
            (timeout?.IsCancellationRequested == true || send?.IsCancellationRequested == true))
        {
            // Both deadlines can race. The peer may have received a partial message either way.
            transport.Dispose();
            if (abortOnSendCancellation && admission.IsCancellationRequested)
                throw;
            throw new IOException("The RTMP transport timed out writing a message.", error);
        }
        finally
        {
            writeLock.Release();
        }
    }

    private async ValueTask WriteBytesAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellation)
    {
        await transport.WriteAsync(bytes, cancellation).ConfigureAwait(false);
        traffic.AddSent(bytes.Length);
    }

    public static int Read24(ReadOnlySpan<byte> bytes) => (bytes[0] << 16) | (bytes[1] << 8) | bytes[2];

    private static void Write24(Span<byte> bytes, int value)
    {
        bytes[0] = (byte)(value >> 16);
        bytes[1] = (byte)(value >> 8);
        bytes[2] = (byte)value;
    }
}

internal sealed class RtmpTransportTraffic
{
    private long bytesSent, bytesReceived;
    private volatile bool started;

    public bool Started => started;
    public long BytesSent => Interlocked.Read(ref bytesSent);
    public long BytesReceived => Interlocked.Read(ref bytesReceived);

    public void Start() => started = true;
    public void AddSent(int bytes) => Interlocked.Add(ref bytesSent, bytes);
    public void AddReceived(int bytes) => Interlocked.Add(ref bytesReceived, bytes);
}
