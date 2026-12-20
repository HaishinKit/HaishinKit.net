using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Sockets;

namespace HaishinKit.Streaming.Rtmp;

// The encoder sends FLV tags over a private loopback connection. RTMP owns the destination socket.
public sealed class FlvPublishBridge : IDisposable
{
    private static readonly byte[] MetadataPrefix = RtmpAmf0.Encode("@setDataFrame");
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);

    public FlvPublishBridge() => listener.Start(1);

    public bool HasEncoder { get; private set; }

    public string EncoderAddress => $"tcp://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";

    public async Task PublishAsync(string destination, Action onPublishing, CancellationToken cancellation)
    {
        using TcpClient encoder = await listener.AcceptTcpClientAsync(cancellation);
        HasEncoder = true;
        listener.Stop();
        using var rtmp = new RtmpPublisher(destination);
        using (var setup = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
        {
            setup.CancelAfter(TimeSpan.FromSeconds(8));
            await rtmp.ConnectAsync(setup.Token);
        }

        using var transfer = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        Task receive = rtmp.ReceiveControlsAsync(transfer.Token);
        Task send = ForwardTagsAsync(encoder.GetStream(), rtmp, onPublishing, transfer.Token);
        try
        {
            Task completed = await Task.WhenAny(send, receive);
            await completed;
            using var close = CancellationTokenSource.CreateLinkedTokenSource(transfer.Token);
            close.CancelAfter(TimeSpan.FromSeconds(2));
            await rtmp.CloseStreamAsync(close.Token);
        }
        finally
        {
            await transfer.CancelAsync();
            try { await Task.WhenAll(send, receive); }
            catch (OperationCanceledException) { }
            catch (IOException) { }
        }
    }

    private static async Task ForwardTagsAsync(Stream encoder, RtmpPublisher rtmp, Action onPublishing,
        CancellationToken cancellation)
    {
        byte[] flv = new byte[9];
        await encoder.ReadExactlyAsync(flv, cancellation);
        if (!flv.AsSpan(0, 3).SequenceEqual("FLV"u8) ||
            BinaryPrimitives.ReadUInt32BigEndian(flv.AsSpan(5)) != 9)
            throw new InvalidDataException("Invalid FLV encoder output.");

        byte[] previousSize = new byte[4];
        await encoder.ReadExactlyAsync(previousSize, cancellation);
        byte[] header = new byte[11];
        bool publishing = false;
        while (true)
        {
            int read = await encoder.ReadAtLeastAsync(header, header.Length, false, cancellation);
            if (read == 0)
                return;
            if (read != header.Length)
                throw new InvalidDataException("Truncated FLV tag header.");
            int length = RtmpChunks.Read24(header.AsSpan(1));
            uint timestamp = (uint)(RtmpChunks.Read24(header.AsSpan(4)) | (header[7] << 24));
            int prefixSize = header[0] == 18 ? MetadataPrefix.Length : 0;
            byte[] body = new byte[length + prefixSize];
            if (prefixSize != 0)
                MetadataPrefix.CopyTo(body, 0);
            await encoder.ReadExactlyAsync(body.AsMemory(prefixSize), cancellation);
            await encoder.ReadExactlyAsync(previousSize, cancellation);
            if (BinaryPrimitives.ReadUInt32BigEndian(previousSize) != length + header.Length)
                throw new InvalidDataException("Invalid FLV tag length.");
            if (header[0] is 8 or 9 or 18)
            {
                using var write = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                write.CancelAfter(TimeSpan.FromSeconds(5));
                await rtmp.SendMediaAsync(header[0], timestamp, body, write.Token);
                if (!publishing && header[0] == 9 && body.Length >= 2 && body[1] == 1)
                {
                    publishing = true;
                    onPublishing();
                }
            }
        }
    }



    public void Dispose() => listener.Stop();
}
