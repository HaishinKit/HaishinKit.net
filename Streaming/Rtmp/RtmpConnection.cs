using System.Collections.Concurrent;

namespace HaishinKit.Streaming.Rtmp;

/// <summary>Owns an RTMP(S) connection to a server application and its logical streams.</summary>
/// <remarks>Create a new instance to reconnect after closing or a failure.</remarks>
public sealed class RtmpConnection : IAsyncDisposable
{
    private readonly RtmpPublisher transport = new("");
    private readonly CancellationTokenSource stopping = new();
    private readonly CancellationToken lifetime;
    private sealed record StreamRequest(RtmpStream.Route Route)
    {
        public TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly ConcurrentDictionary<int, StreamRequest> requests = new();
    private readonly SemaphoreSlim pendingCreates = new(64, 64);
    private readonly ConcurrentDictionary<int, TaskCompletionSource<RtmpChunks.Message?>> calls = new();
    private readonly SemaphoreSlim pendingCalls = new(64, 64);
    private readonly ConcurrentDictionary<uint, RtmpStream.Route> streams = new();
    private readonly object lifecycle = new();
    private Task? opening;
    private Task reader = Task.CompletedTask;
    private Task? disposal;
    private volatile Uri? endpoint;
    private long transaction = 1;
    private volatile bool connected;

    /// <summary>Creates a disconnected client for one RTMP application connection.</summary>
    public RtmpConnection() => lifetime = stopping.Token;

    /// <summary>Reports connection status codes, including connect success, rejection, failure and closure.</summary>
    /// <remarks>Handlers run on the connection worker. Return promptly and never synchronously wait
    /// for operations on this connection. Handler exceptions are isolated from other subscribers.</remarks>
    public event EventHandler<RtmpStatusEventArgs>? StatusChanged;

    /// <summary>Reports application commands invoked by the server on the connection.</summary>
    /// <remarks>Arguments follow the AMF0 command name, transaction ID and command object.
    /// This notification sends no response. Return promptly on the connection worker.</remarks>
    public event EventHandler<RtmpDataEventArgs>? CommandReceived;

    /// <summary>Abort this connection if a media send is cancelled after writing to the wire begins.</summary>
    /// <remarks>Use for a dedicated connection when a caller's send deadline must interrupt the socket write.
    /// Cancellation while queued does not close the connection.</remarks>
    public bool AbortConnectionOnSendCancellation { get; init; }

    /// <summary>Whether the server has accepted the connection and it is still open.</summary>
    public bool IsConnected => connected && !lifetime.IsCancellationRequested;

    /// <summary>The application URI passed to ConnectAsync, or null before the first connection attempt.</summary>
    public Uri? Uri => endpoint;

    /// <summary>The server's capabilities as of the successful connect response.</summary>
    /// <remarks>Before connection, only the H.264 and AAC legacy defaults are assumed.
    /// The snapshot is available from the connect success handler and retained after close.</remarks>
    public RtmpServerCapabilities ServerCapabilities => transport.ServerCapabilities;

    /// <summary>Returns connection-wide byte counters, including RTMP headers and control messages,
    /// once the handshake has finished. Excludes the handshake and TLS overhead.</summary>
    public RtmpTransportStatistics? GetTransportStatistics()
    {
        var traffic = transport.StatisticsTransport;
        return traffic.Started ? new(traffic.BytesSent, traffic.BytesReceived) : null;
    }

    /// <summary>After a successful connect, completes on closure or faults on transport failure.</summary>
    public Task Completion => Volatile.Read(ref reader);

    /// <summary>Connects to an application URL, for example rtmps://host/live.</summary>
    /// <param name="application">Absolute RTMP(S) application URI without credentials, query, fragment or stream name.</param>
    /// <param name="cancellation">Cancels startup only. Use CloseAsync after connection.</param>
    /// <returns>A task that completes when the server accepts the application connection.</returns>
    /// <remarks>Use a new instance for each connection attempt, including retries.</remarks>
    public Task ConnectAsync(Uri application, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(application);
        if (!application.IsAbsoluteUri || application.Scheme is not ("rtmp" or "rtmps") ||
            application.Host.Length == 0 || application.Port == 0 || application.UserInfo.Length != 0 ||
            application.Query.Length != 0 || application.Fragment.Length != 0 ||
            application.AbsolutePath.Trim('/').Length == 0)
            throw new ArgumentException("Expected an RTMP(S) application URL.", nameof(application));

        lock (lifecycle)
        {
            ObjectDisposedException.ThrowIf(disposal is not null, this);
            if (opening is not null)
                throw new InvalidOperationException("Create a new RTMP connection to connect again.");
            endpoint = application;
            return opening = ConnectCoreAsync(application, cancellation);
        }
    }

    private async Task ConnectCoreAsync(Uri application, CancellationToken cancellation)
    {
        // Publish the opening task and leave the caller's lock before invoking any handlers.
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellation, lifetime);
        try
        {
            startup.Token.ThrowIfCancellationRequested();
            string[] playbackFourCc = RtmpInput.GetPlaybackFourCc();
            await transport.OpenApplicationAsync(application, application.AbsolutePath.Trim('/'), playing: null,
                ["hvc1", "vp08", "vp09", "av01", "Opus", "avc1", "mp4a"], startup.Token, playbackFourCc).ConfigureAwait(false);
            startup.Token.ThrowIfCancellationRequested();
        }
        catch
        {
            transport.Dispose();
            var status = transport.ConnectionStatus;
            RtmpStatusEventArgs.Raise(this, StatusChanged,
                status?.IsConnectionError == true ? status : new("NetConnection.Connect.Failed", "error"));
            throw;
        }
        // Make Completion observable from Connect.Success and order it before further server events.
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref reader, ReceiveAsync(start.Task));
        connected = true;
        RtmpStatusEventArgs.Raise(this, StatusChanged,
            transport.ConnectionStatus ?? new("NetConnection.Connect.Success", "status"));
        start.SetResult();
    }

    /// <summary>Creates a logical stream on the connected application.</summary>
    public RtmpStream CreateStream() => new(this);

    /// <summary>Calls a server application method using AMF0 and waits for its transaction reply.</summary>
    /// <param name="command">The application method name.</param>
    /// <param name="arguments">Optional arguments. Supports null, booleans, strings, numeric primitives
    /// converted to double, IReadOnlyList&lt;object?&gt; and IReadOnlyDictionary&lt;string, object?&gt;.
    /// Objects and lists can nest up to 16 levels.</param>
    /// <param name="cancellation">Cancels a queued call or the wait for the reply. A sent call can
    /// still execute on the server. Supply a deadline if a reply is not guaranteed.</param>
    /// <returns>The first AMF0 result after the command object, or null for an empty result.</returns>
    /// <exception cref="ArgumentException">The command or an argument is invalid.</exception>
    /// <exception cref="InvalidOperationException">The connection is not open.</exception>
    /// <exception cref="OperationCanceledException">The caller cancelled the call.</exception>
    /// <exception cref="IOException">The server rejected the call, returned unsupported AMF data,
    /// the connection closed or 64 other calls are already pending.</exception>
    public async Task<object?> CallAsync(string command, IReadOnlyList<object?>? arguments = null,
        CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        if (command.Contains(char.MinValue))
            throw new ArgumentException("The RTMP command name cannot contain NUL.", nameof(command));
        cancellation.ThrowIfCancellationRequested();
        if (!IsConnected)
            throw new InvalidOperationException("Connect to the RTMP application first.");
        int id = NextTransaction();
        if (!pendingCalls.Wait(0))
            throw new IOException("The RTMP connection has too many outstanding calls.");
        try
        {
            var response = new TaskCompletionSource<RtmpChunks.Message?>(TaskCreationOptions.RunContinuationsAsynchronously);
            calls[id] = response;
            if (!IsConnected)
                throw new IOException("The RTMP connection closed before the call.");
            await transport.QueuedCommandAsync(0, lifetime, cancellation, [command, (double)id, null, .. arguments ?? []])
                .ConfigureAwait(false);
            var reply = await response.Task.WaitAsync(cancellation).ConfigureAwait(false);
            if (reply is null)
                throw new IOException("The RTMP connection closed before the call completed.");
            List<object?> fields;
            try { fields = RtmpAmf0.Decode(RtmpPublisher.CommandPayload(reply)); }
            catch (InvalidDataException error)
            {
                throw new IOException("Invalid or unsupported AMF0 call response.", error);
            }
            if (fields[0] is "_error")
                throw new IOException($"RTMP call rejected ({RtmpPublisher.StatusField(fields, "code") ?? "server error"}).");
            return fields.Count > 3 ? fields[3] : null;
        }
        catch (Exception error) when (lifetime.IsCancellationRequested && !cancellation.IsCancellationRequested &&
            error is OperationCanceledException or ObjectDisposedException)
        {
            throw new IOException("The RTMP connection closed during the call.", error);
        }
        finally
        {
            calls.TryRemove(id, out _);
            pendingCalls.Release();
        }
    }

    // RPCs and createStream share one namespace. Never reuse an ID for a delayed reply.
    private int NextTransaction() => checked((int)Interlocked.Increment(ref transaction));

    internal async Task OpenAsync(RtmpStream.Route route, string name, bool playing, CancellationToken cancellation)
    {
        if (!IsConnected)
            throw new InvalidOperationException("The RTMP connection is closed.");
        if (!playing && endpoint is { Scheme: "rtmp", IsLoopback: false })
            throw new NotSupportedException("Remote RTMP publication requires RTMPS.");

        cancellation.ThrowIfCancellationRequested();
        int id = NextTransaction();
        var request = new StreamRequest(route);
        if (!pendingCreates.Wait(0))
            throw new IOException("The RTMP connection has too many outstanding createStream requests.");
        if (!requests.TryAdd(id, request))
        {
            pendingCreates.Release();
            throw new InvalidOperationException("Duplicate RTMP transaction.");
        }

        bool abandoned = false;
        try
        {
            if (!IsConnected)
                throw new IOException("The RTMP connection closed while opening a stream.");
            await transport.QueuedCommandAsync(0, lifetime, cancellation, "createStream", (double)id, null)
                .ConfigureAwait(false);
            try { await request.Ready.Task.WaitAsync(cancellation).ConfigureAwait(false); }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                abandoned = true;
                _ = ReleaseAbandonedStreamAsync(id, request);
                throw;
            }
            bool CanStart() => Owns(route);
            if (playing)
                await transport.SendPlayAsync(route.Id, name, lifetime, cancellation, CanStart).ConfigureAwait(false);
            else
                await transport.QueuedStreamCommandAsync(route.Id, lifetime, cancellation, CanStart, "publish", 0d, null, name, "live")
                    .ConfigureAwait(false);
            await route.Ready.WaitAsync(cancellation).ConfigureAwait(false);
        }
        finally
        {
            if (!abandoned)
                FinishRequest(id);
        }
    }

    private async Task ReleaseAbandonedStreamAsync(int id, StreamRequest request)
    {
        try
        {
            await request.Ready.Task.ConfigureAwait(false);
            await CloseStreamAsync(request.Route).ConfigureAwait(false);
        }
        catch (Exception) { /* The caller has already stopped waiting for this stream. */ }
        finally { FinishRequest(id); }
    }

    private void FinishRequest(int id)
    {
        requests.TryRemove(id, out _);
        pendingCreates.Release();
    }

    // Read only the transaction envelope on the shared reader. A cancelled call has no
    // recipient, and an unsupported result value belongs to its caller, not the connection.
    private bool DispatchReply(RtmpChunks.Message message)
    {
        var payload = RtmpPublisher.CommandPayload(message);
        if (payload.IsEmpty || RtmpAmf0.ReadValue(ref payload) is not ("_result" or "_error") ||
            payload.IsEmpty || RtmpAmf0.ReadValue(ref payload) is not double number ||
            !(number is >= 2 and <= int.MaxValue && number == Math.Truncate(number)))
            return false;

        int id = (int)number;
        if (requests.TryRemove(id, out var request))
            AcceptStream(request, message);
        else if (calls.TryRemove(id, out var call))
            call.TrySetResult(message);
        return true;
    }

    private async Task ReceiveAsync(Task start)
    {
        await start.ConfigureAwait(false);
        Exception? failure = null;
        RtmpStatusEventArgs? closed = null;
        try
        {
            while (true)
            {
                var message = await transport.ReadMessageAsync(lifetime).ConfigureAwait(false);
                if (message.StreamId == 0 && DispatchReply(message))
                    continue;
                var fields = RtmpPublisher.DecodeCommand(message);
                if (message.StreamId == 0 && fields is ["deleteStream", _, _, double deleted, ..] &&
                    deleted is > 0 and <= uint.MaxValue && deleted == Math.Truncate(deleted))
                {
                    if (streams.TryRemove((uint)deleted, out var deletedRoute))
                        deletedRoute.Complete();
                }
                else if (streams.TryGetValue(message.StreamId, out var route))
                    route.Receive(message, fields);
                else if (message.StreamId == 0 && fields is { Count: > 0 } && fields[0] is "close" or "_error")
                    throw new IOException("The RTMP server closed the connection.");
                else if (message.StreamId == 0 && fields is ["onStatus", ..])
                {
                    if (RtmpStatusEventArgs.FromCommand(fields) is not { } status)
                        continue;
                    if (status.Code == "NetConnection.Connect.Closed")
                    {
                        closed = status;
                        return;
                    }
                    RtmpStatusEventArgs.Raise(this, StatusChanged, status);
                }
                else if (message.StreamId == 0 && fields is [string command, ..] &&
                    command is not ("_result" or "deleteStream" or "closeStream") && CommandReceived is { } handlers)
                    RtmpDataEventArgs.Raise(this, handlers, command, fields.Count > 3 ? fields[3..].AsReadOnly() : []);
            }
        }
        catch (Exception error) when (lifetime.IsCancellationRequested &&
            error is OperationCanceledException or IOException or ObjectDisposedException or System.Net.Sockets.SocketException) { }
        catch (Exception error)
        {
            failure = error;
            throw;
        }
        finally
        {
            connected = false;
            foreach (var request in requests.Values)
                request.Ready.TrySetException(failure ?? new IOException("The RTMP connection closed."));
            foreach (var call in calls.Values)
                call.TrySetResult(null);
            foreach (var route in streams.Values)
                route.Complete(failure);
            requests.Clear();
            calls.Clear();
            streams.Clear();
            transport.Dispose();
            RtmpStatusEventArgs.Raise(this, StatusChanged,
                closed ?? new("NetConnection.Connect.Closed", "status"));
        }
    }

    private void AcceptStream(StreamRequest request, RtmpChunks.Message message)
    {
        try
        {
            var fields = RtmpAmf0.Decode(RtmpPublisher.CommandPayload(message));
            if (fields[0] is "_error")
                throw new IOException("The RTMP server rejected createStream.");
            uint id = RtmpPublisher.ReadStreamId(fields);
            request.Route.Id = id;
            if (!streams.TryAdd(id, request.Route))
                throw new InvalidDataException("The server reused an active RTMP stream ID.");
            request.Ready.TrySetResult();
        }
        catch (Exception error) when (error is IOException or InvalidDataException)
        {
            request.Ready.TrySetException(error);
        }
    }

    private bool Owns(RtmpStream.Route route) => !route.IsClosed &&
        streams.TryGetValue(route.Id, out var active) && ReferenceEquals(active, route);

    internal Task SendAsync(RtmpStream.Route route, byte type, uint timestamp, ReadOnlyMemory<byte> payload,
        CancellationToken cancellation) =>
        transport.SendMediaAsync(route.Id, type, timestamp, payload, lifetime, cancellation,
            () => Owns(route), AbortConnectionOnSendCancellation);

    internal async Task CloseStreamAsync(RtmpStream.Route route)
    {
        route.Complete();
        if (streams.TryRemove(new KeyValuePair<uint, RtmpStream.Route>(route.Id, route)) && IsConnected)
        {
            Task deletion = DeleteClosedStreamAsync(route.Id);
            try { await deletion.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); }
            catch (TimeoutException) { /* Leave the pending command to the connection lifetime. */ }
        }
    }

    private async Task DeleteClosedStreamAsync(uint id)
    {
        try { await DeleteStreamAsync(id).ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or System.Net.Sockets.SocketException or ObjectDisposedException or OperationCanceledException) { }
    }

    private Task DeleteStreamAsync(uint id) =>
        transport.CommandAsync(0, lifetime, "deleteStream", 0d, null, (double)id);

    /// <summary>Closes the socket and ends all logical streams and pending calls on it.</summary>
    /// <returns>The same shutdown task for every call. Reconnection requires a new instance.</returns>
    public Task CloseAsync()
    {
        lock (lifecycle)
            return disposal ??= DisposeCoreAsync();
    }

    /// <summary>Closes the connection and releases its resources. Safe after CloseAsync.</summary>
    public ValueTask DisposeAsync() => new(CloseAsync());

    private async Task DisposeCoreAsync()
    {
        await stopping.CancelAsync().ConfigureAwait(false);
        transport.Dispose();
        await (opening ?? Task.CompletedTask).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await Completion.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        stopping.Dispose();
    }
}

/// <summary>Cumulative RTMP bytes on one connection, across all media and control streams.</summary>
public readonly record struct RtmpTransportStatistics(long BytesSent, long BytesReceived);
