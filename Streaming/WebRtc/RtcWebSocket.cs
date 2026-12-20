using System.IO;
using System.Net.WebSockets;
using System.Text;

namespace HaishinKit.Streaming.WebRtc;

/// <summary>A complete text or binary WebSocket message.</summary>
public sealed record RtcWebSocketMessage(WebSocketMessageType MessageType, ReadOnlyMemory<byte> Data)
{
    /// <summary>Decodes the message bytes as UTF-8.</summary>
    public string Text => Encoding.UTF8.GetString(Data.Span);
}

/// <summary>A single-use WebSocket client for application signaling.</summary>
/// <remarks>One send and one receive may run concurrently. Await pending operations before closing.</remarks>
public sealed class RtcWebSocket : IDisposable
{
    private readonly ClientWebSocket socket = new();
    private readonly int maxMessageBytes;

    public RtcWebSocket(int maxMessageBytes = 1024 * 1024)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxMessageBytes);
        this.maxMessageBytes = maxMessageBytes;
    }

    /// <summary>Configures the .NET WebSocket client before connecting, including headers and TLS trust.</summary>
    public ClientWebSocketOptions Options => socket.Options;

    /// <summary>Gets the state of the underlying connection.</summary>
    public WebSocketState State => socket.State;

    public Task ConnectAsync(Uri uri, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!uri.IsAbsoluteUri || uri.Scheme is not ("ws" or "wss") || uri.UserInfo.Length != 0)
            throw new ArgumentException("Use an absolute ws or wss URI without user information.", nameof(uri));
        return socket.ConnectAsync(uri, cancellation);
    }

    public ValueTask SendTextAsync(string text, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (Encoding.UTF8.GetByteCount(text) > maxMessageBytes)
            throw new ArgumentException("The text message exceeds the configured limit.", nameof(text));
        return socket.SendAsync(Encoding.UTF8.GetBytes(text).AsMemory(), WebSocketMessageType.Text, true, cancellation);
    }

    /// <summary>Reads one complete message, or null when the peer sends a close frame.</summary>
    public async ValueTask<RtcWebSocketMessage?> ReceiveAsync(CancellationToken cancellation = default)
    {
        byte[] buffer = new byte[Math.Min(8192, maxMessageBytes)];
        ValueWebSocketReceiveResult received = await socket.ReceiveAsync(buffer.AsMemory(), cancellation).ConfigureAwait(false);
        if (received.MessageType == WebSocketMessageType.Close)
            return null;
        if (received.EndOfMessage)
            return new(received.MessageType, buffer.AsMemory(0, received.Count));

        using var message = new MemoryStream();
        WebSocketMessageType type = received.MessageType;
        while (true)
        {
            if (received.Count > maxMessageBytes - message.Length)
            {
                socket.Abort();
                throw new InvalidDataException("The received message exceeds the configured limit.");
            }
            message.Write(buffer, 0, received.Count);
            if (received.EndOfMessage)
                return new(type, message.ToArray());

            received = await socket.ReceiveAsync(buffer.AsMemory(), cancellation).ConfigureAwait(false);
            if (received.MessageType == WebSocketMessageType.Close)
                return null;
        }
    }

    public Task CloseAsync(WebSocketCloseStatus status = WebSocketCloseStatus.NormalClosure,
        string? description = null, CancellationToken cancellation = default) =>
        socket.CloseAsync(status, description, cancellation);

    public void Dispose() => socket.Dispose();
}
