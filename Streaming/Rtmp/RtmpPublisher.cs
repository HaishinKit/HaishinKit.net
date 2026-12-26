using System.Buffers.Binary;
using System.IO;
using System.Net.Security;
using System.Security.Authentication;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace HaishinKit.Streaming.Rtmp;

// Publish-side RTMPConnection, RTMPHandshake and RTMPStream adapted from HaishinKit.swift.
public sealed class RtmpPublisher(string destination) : IRtmpPublication
{
    private readonly TcpClient client = new() { NoDelay = true };
    private SslStream? tls;
    private RtmpChunks chunks = null!;
    internal RtmpTransportTraffic StatisticsTransport { get; } = new();
    internal RtmpStatusEventArgs? ConnectionStatus { get; private set; }
    internal RtmpServerCapabilities ServerCapabilities { get; private set; } = new(null);
    RtmpServerCapabilities IRtmpPublication.ServerCapabilities => ServerCapabilities;
    private readonly MediaTrafficCounter media = new();

    public ConnectionStatistics GetStatistics(bool resetInterval = false)
    {
        var transport = StatisticsTransport;
        return transport.Started ? media.Read(resetInterval, transport.BytesSent, transport.BytesReceived) :
            media.Read(resetInterval);
    }

    internal void CountMedia(byte type, int bytes)
    {
        if (type is 8 or 9)
            media.Add(type == 9, bytes);
    }

    private uint streamId;
    private uint acknowledgementWindow;
    private long lastAcknowledgement;

    public static bool TryGetLocalDestination(string input, out string destination) =>
        TryGetPublishDestination(input, allowRemoteTls: false, out destination);

    public static bool TryGetDestination(string input, out string destination) =>
        TryGetPublishDestination(input, allowRemoteTls: true, out destination);

    private static bool TryGetPublishDestination(string input, bool allowRemoteTls, out string destination)
    {
        destination = "";
        if (!TryParseUrl(input, out var uri))
            return false;

        bool local = uri.Host is "localhost" or "127.0.0.1";
        if (!local && !(allowRemoteTls && uri.Scheme == "rtmps"))
            return false;

        destination = new UriBuilder(uri)
        {
            Host = uri.Scheme == "rtmp" ? "127.0.0.1" : uri.Host,
            Port = Port(uri)
        }.Uri.AbsoluteUri;
        return true;
    }

    public Task ConnectAsync(CancellationToken cancellation) => OpenAsync(false, cancellation);
    internal Task PlayAsync(CancellationToken cancellation, string[] enhancedFourCc, bool hlgPlayback) =>
        OpenAsync(true, cancellation, enhancedFourCc, hlgPlayback);

    Task IRtmpPublication.ConnectAsync(StreamPublishFormat format, CancellationToken cancellation) =>
        OpenAsync(false, cancellation, RtmpMultitrack.Codecs(format), publication: format);

    private async Task OpenAsync(bool playing, CancellationToken cancellation, string[]? enhancedFourCc = null,
        bool hlgPlayback = false, StreamPublishFormat? publication = null)
    {
        Uri uri;
        if (playing)
            uri = ParsePlaybackUrl(destination);
        else if (TryGetDestination(destination, out string normalized))
            uri = new Uri(normalized);
        else
            throw new ArgumentException("Expected a loopback RTMP or an RTMPS URL.", nameof(destination));
        string path = uri.AbsolutePath.Trim('/');
        int separator = path.LastIndexOf('/');
        string app = path[..separator];
        string name = Uri.UnescapeDataString(path[(separator + 1)..]);
        await OpenApplicationAsync(uri, app, playing, enhancedFourCc, cancellation, hlgPlayback: hlgPlayback).ConfigureAwait(false);
        if (publication != null) ServerCapabilities.RequireMultitrack(publication);
        await CommandAsync(0, cancellation, "createStream", 2d, null);
        List<object?> result = await WaitForResultAsync(2, cancellation);
        streamId = ReadStreamId(result);

        if (playing)
        {
            await SendPlayAsync(streamId, name, cancellation).ConfigureAwait(false);
            return;
        }

        await CommandAsync(streamId, cancellation, "publish", 0d, null, name, "live");
        while (true)
        {
            var command = await ReadCommandAsync(cancellation);
            if (command.Count > 0 && command[0] is "_error")
                throw new IOException("RTMP publish command was rejected.");
            if (command.Count == 0 || command[0] is not "onStatus")
                continue;
            string? code = StatusField(command, "code");
            if (code == "NetStream.Publish.Start")
                return;
            if (StatusField(command, "level") == "error")
                throw new IOException("RTMP publication was rejected.");
        }
    }

    internal async Task OpenApplicationAsync(Uri uri, string app, bool? playing, string[]? enhancedFourCc,
        CancellationToken cancellation, string[]? playbackFourCc = null, bool hlgPlayback = false)
    {
        int port = Port(uri);
        string connectionUrl = new UriBuilder(uri) { Port = port, Path = app }.Uri.AbsoluteUri;
        await client.ConnectAsync(uri.IdnHost, port, cancellation);
        Stream transport = client.GetStream();
        if (uri.Scheme == "rtmps")
        {
            var secure = new SslStream(transport);
            tls = secure;
            try
            {
                var options = new SslClientAuthenticationOptions { TargetHost = uri.IdnHost };
                await secure.AuthenticateAsClientAsync(options, cancellation);
                transport = secure;
            }
            catch (AuthenticationException error)
            {
                throw new IOException("RTMPS TLS authentication failed.", error);
            }
        }
        await HandshakeAsync(transport, cancellation);
        chunks = new RtmpChunks(transport, StatisticsTransport, playing is null ? TimeSpan.FromSeconds(5) : null);

        var properties = new Dictionary<string, object?>
        {
            ["app"] = app,
            ["tcUrl"] = connectionUrl,
            ["flashVer"] = "FMLE/3.0 (compatible; HaishinStudio)",
            ["fpad"] = false,
            ["capabilities"] = 15d,
#if WINDOWS
            ["audioCodecs"] = 1024d,
#else
            ["audioCodecs"] = playing == false || Codecs.AudioCodec.IsAacDecoderAvailable ? 1024d : 0d,
#endif
            ["videoCodecs"] = playing == false || (playbackFourCc ?? enhancedFourCc)?.Contains("avc1") == true ? 128d : 0d,
            ["videoFunction"] = 1 | 4 | (hlgPlayback ? 2 : 0), // Seek, metadata and optional HDR playback.
            ["capsEx"] = RtmpModEx.Capabilities | RtmpMultitrack.Capability,
            ["objectEncoding"] = 0d
        };
        if (enhancedFourCc is { Length: > 0 })
        {
            properties["fourCcList"] = enhancedFourCc;
            foreach (var group in enhancedFourCc.GroupBy(codec => codec is "Opus" or "mp4a"))
            {
                properties[group.Key ? "audioFourCcInfoMap" : "videoFourCcInfoMap"] = group.ToDictionary(
                    codec => codec, codec => (object?)(playing switch
                    {
                        true => 1d,
                        false => 2d,
                        null => playbackFourCc!.Contains(codec) ? 3d : 2d
                    }));
            }
        }
        await CommandAsync(0, cancellation, "connect", 1d, properties);
        await WaitForResultAsync(1, cancellation);
        await chunks.SetSendSizeAsync(4096, cancellation);
    }

    internal static uint ReadStreamId(List<object?> result)
    {
        if (result.Count < 4 || result[3] is not double id ||
            !double.IsFinite(id) || id <= 0 || id > uint.MaxValue || id != Math.Truncate(id))
            throw new InvalidDataException("RTMP server returned an invalid stream id.");
        return (uint)id;
    }

    internal async Task SendPlayAsync(uint id, string name, CancellationToken cancellation,
        CancellationToken? queueCancellation = null, Func<bool>? canWrite = null)
    {
        byte[] bufferLength = new byte[10];
        bufferLength[1] = 3;
        BinaryPrimitives.WriteUInt32BigEndian(bufferLength.AsSpan(2), id);
        BinaryPrimitives.WriteUInt32BigEndian(bufferLength.AsSpan(6), 300);
        await chunks.WriteAsync(2, 4, 0, 0, bufferLength, cancellation, queueCancellation, canWrite);
        await chunks.WriteAsync(3, 20, id, 0, RtmpAmf0.Encode("play", 0d, null, name, -2d), cancellation, queueCancellation, canWrite);
    }

    internal static Uri ParsePlaybackUrl(string text) =>
        TryParseUrl(text, out var uri) ? uri :
            throw new ArgumentException("Expected an RTMP or RTMPS URL with an application and stream name.", nameof(text));

    private static bool TryParseUrl(string text, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Uri? uri) =>
        Uri.TryCreate(text.Trim(), UriKind.Absolute, out uri) &&
        uri.Scheme is "rtmp" or "rtmps" && uri.Host.Length != 0 && uri.UserInfo.Length == 0 &&
        uri.Query.Length == 0 && uri.Fragment.Length == 0 && uri.Port != 0 &&
        uri.AbsolutePath.Trim('/').Split('/').Length >= 2;

    private static int Port(Uri uri) => uri.Port >= 0 ? uri.Port : uri.Scheme == "rtmps" ? 443 : 1935;

    internal static async Task HandshakeAsync(Stream transport, CancellationToken cancellation)
    {
        const int signatureSize = 1536;
        uint start = (uint)Environment.TickCount64;
        var request = new byte[signatureSize + 1];
        request[0] = 3;
        BinaryPrimitives.WriteUInt32BigEndian(request.AsSpan(1), start);
        RandomNumberGenerator.Fill(request.AsSpan(9));
        await transport.WriteAsync(request, cancellation);

        var response = new byte[signatureSize + 1];
        await transport.ReadExactlyAsync(response, cancellation);
        if (response[0] != 3)
            throw new InvalidDataException("RTMP handshake version is unsupported.");
        byte[] echo = response[1..];
        BinaryPrimitives.WriteUInt32BigEndian(echo.AsSpan(4), unchecked((uint)Environment.TickCount64 - start));
        await transport.WriteAsync(echo, cancellation);
        await transport.ReadExactlyAsync(response.AsMemory(0, signatureSize), cancellation);
    }

    internal Task CommandAsync(uint id, CancellationToken cancellation, params object?[] fields) =>
        chunks.WriteAsync(3, 20, id, 0, RtmpAmf0.Encode(fields), cancellation);

    internal Task QueuedCommandAsync(uint id, CancellationToken cancellation, CancellationToken queueCancellation,
        params object?[] fields) =>
        chunks.WriteAsync(3, 20, id, 0, RtmpAmf0.Encode(fields), cancellation, queueCancellation);

    internal Task QueuedStreamCommandAsync(uint id, CancellationToken cancellation, CancellationToken queueCancellation,
        Func<bool> canWrite, params object?[] fields) =>
        chunks.WriteAsync(3, 20, id, 0, RtmpAmf0.Encode(fields), cancellation, queueCancellation, canWrite);

    private async Task<List<object?>> WaitForResultAsync(int transaction, CancellationToken cancellation)
    {
        while (true)
        {
            var command = await ReadCommandAsync(cancellation);
            if (command.Count < 2 || command[1] is not double number || number != transaction)
                continue;
            if (transaction == 1 && command[0] is "_result" or "_error")
            {
                string fallback = command[0] is "_error" ? "NetConnection.Connect.Rejected"
                    : StatusField(command, "level") == "error" ? "NetConnection.Connect.Failed"
                    : "NetConnection.Connect.Success";
                ConnectionStatus = RtmpStatusEventArgs.FromCommand(command, fallback);
                if (command[0] is "_error" || ConnectionStatus?.IsConnectionError == true)
                    throw new IOException("RTMP server rejected the connection.");
                ServerCapabilities = new(ConnectionStatus?.Info, command.ElementAtOrDefault(2) as Dictionary<string, object?>);
            }
            if (command[0] is "_result")
                return command;
            if (command[0] is "_error")
                throw new IOException("RTMP server rejected the connection or stream.");
        }
    }

    internal static string? StatusField(List<object?> command, string name) =>
        command.OfType<Dictionary<string, object?>>().LastOrDefault()?.GetValueOrDefault(name) as string;

    private async Task<List<object?>> ReadCommandAsync(CancellationToken cancellation)
    {
        while (true)
        {
            RtmpChunks.Message message = await ReadMessageAsync(cancellation);
            if (DecodeCommand(message) is { } command)
                return command;
        }
    }

    internal static ReadOnlySpan<byte> CommandPayload(RtmpChunks.Message message) => message.Type switch
    {
        20 => message.Payload,
        17 when message.Payload.Length > 0 && message.Payload[0] == 0 => message.Payload.AsSpan(1),
        _ => default
    };

    internal static List<object?>? DecodeCommand(RtmpChunks.Message message)
    {
        var payload = CommandPayload(message);
        return payload.IsEmpty ? null : RtmpAmf0.Decode(payload);
    }

    internal async Task<RtmpChunks.Message> ReadMessageAsync(CancellationToken cancellation)
    {
        var message = await chunks.ReadAsync(cancellation);
        await HandleControlAsync(message.Type, message.Payload, cancellation);
        return message;
    }

    internal async ValueTask<RtmpChunks.PlaybackMessage> ReadPlaybackAsync(CancellationToken cancellation)
    {
        var message = await chunks.ReadPlaybackAsync(cancellation);
        await HandleControlAsync(message.Type, message.Payload, cancellation);
        return message;
    }

    private async ValueTask HandleControlAsync(byte type, Memory<byte> data, CancellationToken cancellation)
    {
        switch (type)
        {
            case 1 when data.Length == 4:
                chunks.SetReceiveSize(BinaryPrimitives.ReadUInt32BigEndian(data.Span));
                break;
            case 2 when data.Length == 4:
                chunks.Abort(BinaryPrimitives.ReadUInt32BigEndian(data.Span));
                break;
            case 4 when data.Length == 6 && BinaryPrimitives.ReadUInt16BigEndian(data.Span) == 6:
                data.Span[1] = 7;
                await chunks.WriteAsync(2, 4, 0, 0, data, cancellation);
                break;
            case 5 when data.Length == 4:
                acknowledgementWindow = BinaryPrimitives.ReadUInt32BigEndian(data.Span);
                break;
        }
        if (acknowledgementWindow > 0 && chunks.BytesReceived - lastAcknowledgement >= acknowledgementWindow)
        {
            var acknowledgement = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(acknowledgement, unchecked((uint)chunks.BytesReceived));
            await chunks.WriteAsync(2, 3, 0, 0, acknowledgement, cancellation);
            lastAcknowledgement = chunks.BytesReceived;
        }
    }

    internal bool IsMediaStream(uint id) => streamId == id;

    public async Task ReceiveControlsAsync(CancellationToken cancellation)
    {
        while (true)
        {
            var command = await ReadCommandAsync(cancellation);
            if (command.Count > 0 && (command[0] is "close" or "_error" ||
                command[0] is "onStatus" && StatusField(command, "level") == "error"))
                throw new IOException("RTMP server closed the publication.");
        }
    }

    public async Task SendMediaAsync(byte type, uint timestamp, ReadOnlyMemory<byte> payload, CancellationToken cancellation)
    {
        await SendMediaAsync(streamId, type, timestamp, payload, cancellation).ConfigureAwait(false);
        CountMedia(type, payload.Length);
    }

    internal Task SendMediaAsync(uint id, byte type, uint timestamp, ReadOnlyMemory<byte> payload, CancellationToken cancellation,
        CancellationToken? queueCancellation = null, Func<bool>? canWrite = null, bool abortOnSendCancellation = false)
    {
        byte chunkId = type switch { 8 => 4, 9 => 6, 18 => 5, _ => throw new ArgumentOutOfRangeException(nameof(type)) };
        return chunks.WriteAsync(chunkId, type, id, timestamp, payload, cancellation, queueCancellation, canWrite, abortOnSendCancellation);
    }

    public Task CloseStreamAsync(CancellationToken cancellation) =>
        CommandAsync(streamId, cancellation, "closeStream", 0d, null);

    public void Dispose()
    {
        tls?.Dispose();
        client.Dispose();
    }
}
