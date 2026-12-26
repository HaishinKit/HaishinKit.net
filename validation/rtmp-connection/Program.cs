using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using HaishinKit.Codecs;
using HaishinKit.Mixer;
using HaishinKit.Streaming.Rtmp;
using HaishinKit.Streaming;

PlaybackChunkCheck.Run();
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
var token = timeout.Token;
using var listener = new TcpListener(IPAddress.Loopback, 0);
listener.Start();
var application = new Uri($"rtmp://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/live");
var abandonedReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var sendLateResult = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
Task server = RunServerAsync(listener, abandonedReceived, sendLateResult.Task, token);
await using var connection = new RtmpConnection();
if (connection.GetTransportStatistics() is not null)
    throw new InvalidDataException("A connection without a handshake reported transport counters.");
await connection.ConnectAsync(application, token);
if (connection.GetTransportStatistics() is not { BytesSent: > 0, BytesReceived: > 0 })
    throw new InvalidDataException("The connection did not report RTMP control traffic.");
await using var publication = connection.CreateStream();
await using var playback = connection.CreateStream();

var format = new StreamPublishFormat(new(VideoStreamCodec.H264AnnexB, 160, 96, 30, default),
    new(AudioStreamCodec.AacRaw, 48000, 2, new byte[] { 0x11, 0x90 }));
Task publish = publication.PublishAsync("camera",
    format with { Video = format.Video with { FrameRate = 15, MaxBFrames = 16 } }, token);
Task play = playback.PlayAsync("monitor", token);
await Task.WhenAll(publish, play);
while (playback.GetStatistics().Total.AudioBytes == 0)
{
    await Task.Delay(10, token);
    if (playback.Completion.IsCompleted)
        await playback.Completion;
}
if (playback.GetStatistics().Total.AudioBytes != 1)
    throw new InvalidDataException("Media from a different stream reached the playback decoder.");

if (playback.PlaybackState != RtmpPlaybackState.WaitingForMedia)
    throw new InvalidDataException("An audio-only input was ready for presentation.");

await using (var rejected = connection.CreateStream())
{
    try
    {
        await rejected.PlayAsync("deleted", token);
        throw new InvalidOperationException("The server-deleted stream started playing.");
    }
    catch (IOException) { }
    catch (InvalidOperationException error) when (error.Message == "The RTMP stream has closed.") { }
}

await using (var abandoned = connection.CreateStream())
{
    using var cancelCreate = CancellationTokenSource.CreateLinkedTokenSource(token);
    Task waitingForCreate = abandoned.PublishAsync("abandoned", format, cancelCreate.Token);
    await abandonedReceived.Task.WaitAsync(token);
    await cancelCreate.CancelAsync();
    try
    {
        await waitingForCreate;
        throw new InvalidOperationException("The cancelled createStream did not stop waiting.");
    }
    catch (OperationCanceledException) when (cancelCreate.IsCancellationRequested) { }
}
sendLateResult.TrySetResult();
await playback.DisposeAsync();
if (!connection.IsConnected || publication.Completion.IsCompleted)
    throw new InvalidOperationException("Closing playback also closed the connection or publication.");
// At 15 fps the second encoder batch can arrive more than two seconds after
// the first audio sample. Keep the final 16 pictures pending until clean close.
await publication.SendAudioAsync(new(new byte[] { 1, 2, 3 }, TimeSpan.Zero), token);
byte[] key = [0, 0, 1, 0x67, 0x4d, 0, 0x20, 0, 0, 1, 0x68, 1, 0, 0, 1, 0x65, 1];
byte[] delta = [0, 0, 1, 0x41, 1];
int[] order = [0, 17, .. Enumerable.Range(1, 16), 33, .. Enumerable.Range(18, 15)];
foreach (int index in order)
    await publication.SendVideoAsync(new(index == 0 ? key : delta, TimeSpan.FromMilliseconds(index * 67)), token);
await publication.SendAudioAsync(new(new byte[] { 4 }, TimeSpan.FromMilliseconds(2225)), token);
await publication.DisposeAsync();
await server;
await VerifyConnectionRejectionAsync(listener, application, token);
await VerifyPlaybackStatusAsync(listener, application, token);
await VerifyReusableStreamAsync(listener, application, format, token);
await VerifyEnhancedAsync(listener, application, token);
await VerifyEnhancedHeadersAsync(listener, application, format, key, token);
await VerifyAvcRefreshAsync(listener, application, format, key, token);
await VerifyAggregateAsync(listener, application, waitForPlayStart: true, token);
await VerifyAggregateAsync(listener, application, waitForPlayStart: false, token);
await VerifyAggregateAsync(listener, application, waitForPlayStart: true, token, hlg: true);
await VerifyBlockedWriteAsync(token);
await VerifyIsolatedWriteCancellationAsync(token);
await VerifyConnectionWriteCancellationAsync(format, dedicated: true, token);
await VerifyConnectionWriteCancellationAsync(format, dedicated: false, token);
Console.WriteLine("Concurrent play/publish used one socket and isolated stream traffic and lifecycle.");
if (args.Contains("--native"))
{
    using var nativeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    await VerifyAutomaticSelectionAsync(listener, application, nativeTimeout.Token);
}

static async Task VerifyAutomaticSelectionAsync(TcpListener listener, Uri application, CancellationToken token)
{
    foreach (var (offer, pinVideo, pinAudio, video, audio) in new[]
    {
        (false, false, false, VideoStreamCodec.H264AnnexB, AudioStreamCodec.AacRaw),
        (true, false, false, VideoStreamCodec.Vp9, AudioStreamCodec.Opus),
        (true, true, false, VideoStreamCodec.H264AnnexB, AudioStreamCodec.Opus),
        (true, false, true, VideoStreamCodec.Vp9, AudioStreamCodec.AacRaw)
    })
    {
        await using var connection = new RtmpConnection();
        var connecting = connection.ConnectAsync(application, token);
        using var peer = await listener.AcceptTcpClientAsync(token);
        var info = new Dictionary<string, object?>();
        if (offer)
        {
            info["videoFourCcInfoMap"] = new Dictionary<string, object?>
                { ["hvc1"] = 2, ["av01"] = 2, ["vp09"] = 4, ["vp08"] = 1 };
            info["audioFourCcInfoMap"] = new Dictionary<string, object?> { ["Opus"] = 1 };
        }
        var chunks = await AcceptApplicationAsync(peer.GetStream(), token, info: info);
        await connecting;
        await using var stream = new RtmpStream(connection) { AutomaticCodecSelection = true };
        stream.VideoSettings = new VideoCodecSettings { Bitrate = 400_000 };
        if (pinVideo) stream.VideoSettings = stream.VideoSettings with { Codec = VideoStreamCodec.H264AnnexB };
        if (pinAudio) stream.AudioSettings = new AudioCodecSettings { Codec = AudioStreamCodec.AacRaw };
        var mixer = new MediaMixer(160, 96);
        mixer.AddOutput(stream);
        var start = stream.PublishAsync("auto", token);
        var accept = AcceptStreamAsync(chunks, 1, "publish", "auto", "NetStream.Publish.Start", token);
        await Task.WhenAny(start, accept).Unwrap();
        await Task.WhenAll(start, accept);
        if (stream.SelectedVideoCodec != video || stream.SelectedAudioCodec != audio)
            throw new InvalidDataException($"Expected {video}/{audio}, got {stream.SelectedVideoCodec}/{stream.SelectedAudioCodec}.");
        // Let a clean server stop race queued pictures and audio, including encoder drain.
        byte[] picture = new byte[mixer.VideoFrameBytes];
        short[] sound = new short[3200];
        for (int i = 0; i < 12; i++)
        {
            var pts = TimeSpan.FromTicks(i * TimeSpan.TicksPerSecond / 30);
            mixer.MixVideo([], picture, pts);
            mixer.MixAudio([], sound, pts, 48000);
        }
        if (pinVideo || pinAudio)
            await Reply(chunks, 0, token, "deleteStream", 0d, null, 1d);
        else
            await Reply(chunks, 1, token, "onStatus", 0d, null,
                new Dictionary<string, object?> { ["code"] = "NetStream.Unpublish.Success" });
        await stream.Completion.WaitAsync(token);
        if (!connection.IsConnected || stream.State != RtmpStreamState.Idle)
            throw new InvalidDataException("A clean server stop ended the application connection.");
        if (stream.SelectedVideoCodec != null || stream.SelectedAudioCodec != null)
            throw new InvalidDataException("Selection leaked into the next publication.");
        mixer.RemoveOutput(stream);
        Console.WriteLine($"PASS: automatic mixer selection {video}/{audio} with offer={offer}, pinned={pinVideo}/{pinAudio}.");
    }
}

static async Task VerifyConnectionRejectionAsync(TcpListener listener, Uri application, CancellationToken token)
{
    foreach (string result in new[] { "_error", "_result" })
    {
        await using var connection = new RtmpConnection();
        RtmpStatusEventArgs? rejection = null;
        connection.StatusChanged += (_, _) => throw new InvalidOperationException("Subscriber failure.");
        connection.StatusChanged += (_, e) => rejection = e;
        var connecting = connection.ConnectAsync(application, token);
        using var peer = await listener.AcceptTcpClientAsync(token);
        await AcceptApplicationAsync(peer.GetStream(), token, result,
            new() { ["level"] = "error", ["description"] = "denied", ["detail"] = 12 });
        await ExpectFailureAsync<IOException>(() => connecting, token);
        string code = result == "_error" ? "NetConnection.Connect.Rejected" : "NetConnection.Connect.Failed";
        if (connection.IsConnected || rejection?.Code != code || rejection.Description != "denied" ||
            rejection.Info["detail"] is not 12d)
            throw new InvalidDataException("Missing RTMP connection rejection details.");
    }
}

static async Task VerifyPlaybackStatusAsync(TcpListener listener, Uri application, CancellationToken token)
{
    // Keep the socket open so a missed status cannot pass as a transport failure.
    foreach (var (started, id, method, argument, failed) in new (bool, uint, string, object?, bool)[]
    {
        (false, 3, "onStatus", new Dictionary<string, object?> { ["level"] = "error", ["code"] = "Relay.AccessDenied" }, true),
        (true, 3, "onStatus", new Dictionary<string, object?> { ["level"] = "error" }, true),
        (true, 3, "onStatus", new Dictionary<string, object?> { ["level"] = "error", ["code"] = "NetStream.Play.Stop" }, true),
        (true, 0, "_error", null, true),
        (true, 3, "onStatus", new Dictionary<string, object?> { ["code"] = "NetStream.Publish.BadName" }, true),
        (true, 3, "onStatus", new Dictionary<string, object?> { ["code"] = "NetStream.Play.Complete" }, false),
        (true, 3, "onStatus", new Dictionary<string, object?> { ["code"] = "NetStream.Unpublish.Success" }, false),
        (true, 0, "deleteStream", 3d, false)
    })
    {
        await using var input = StreamSessionFactory.CreatePlaybackSession($"{application}/status");
        var opening = input.ConnectAsync(token);
        using var peer = await listener.AcceptTcpClientAsync(token);
        var chunks = await AcceptApplicationAsync(peer.GetStream(), token);
        await ReadStreamRequestAsync(chunks, 3, "play", "status", token);
        if (started)
        {
            var unrelated = new Dictionary<string, object?> { ["code"] = "NetStream.Play.Failed" };
            await Reply(chunks, 2, token, "onStatus", 0d, null, unrelated);
            await Reply(chunks, 0, token, "deleteStream", 0d, null, 2d);
            await Reply(chunks, 3, token, "onPeer", 0d, null, unrelated);
            await Reply(chunks, 3, token, "onStatus", 0d, null,
                new Dictionary<string, object?> { ["level"] = "warning", ["code"] = "Relay.Buffering" });
            await Reply(chunks, 3, token, "onStatus", 0d, null,
                new Dictionary<string, object?> { ["code"] = "NetStream.Play.Start" });
            await opening.WaitAsync(token);
        }
        await Reply(chunks, id, token, method, 0d, null, argument);
        if (!started)
            await ExpectFailureAsync<IOException>(() => opening.WaitAsync(TimeSpan.FromSeconds(3), token), token);
        await foreach (var entry in input.WatchLifecycleAsync(token))
        {
            if (entry.Kind != StreamSessionEventKind.SessionClosed) continue;
            var expected = failed ? StreamPlaybackState.Failed : StreamPlaybackState.Ended;
            if (input.PlaybackState != expected || (failed ? entry.Error is not IOException : entry.Error != null))
                throw new InvalidDataException($"Expected {expected} for {method} on stream {id}, got {input.PlaybackState}.", entry.Error);
            break;
        }
    }

    await using var receiver = StreamSessionFactory.CreateRtmpListenerSession(0);
    await receiver.ConnectAsync(token);
    foreach (byte[] placeholder in new byte[][] { [0xaf, 0], [0xaf] })
    {
        using var publisher = new RtmpPublisher($"rtmp://127.0.0.1:{receiver.LocalEndpoint!.Port}/live/status");
        await publisher.ConnectAsync(token);
        await publisher.SendMediaAsync(8, 0, placeholder, token);
        while (receiver.GetStatistics()?.Total.AudioUnits != 1) await Task.Delay(10, token);
        if (receiver.PlaybackState != StreamPlaybackState.Connected || receiver.GetStatistics()?.Total.AudioBytes != placeholder.Length)
            throw new InvalidDataException("A listener retained bytes from a previous publisher.");
        await publisher.CloseStreamAsync(token);
        while (receiver.PlaybackState != StreamPlaybackState.Listening) await Task.Delay(10, token);
    }
    Console.WriteLine("PASS: dedicated playback failures and stops, command isolation and local publisher close.");
    await PreviewDisconnect.CheckAsync(token);
}

static async Task VerifyReusableStreamAsync(TcpListener listener, Uri application, StreamPublishFormat format,
    CancellationToken token)
{
    await using var connection = new RtmpConnection();
    try
    {
        await using var premature = new RtmpStream(connection);
        throw new InvalidDataException("Created a stream before connecting.");
    }
    catch (InvalidOperationException) { }
    var connectionCodes = new ConcurrentQueue<string>();
    connection.StatusChanged += (_, status) => connectionCodes.Enqueue(status.Code);
    var connecting = connection.ConnectAsync(application, token);
    using var peer = await listener.AcceptTcpClientAsync(token);
    var chunks = await AcceptApplicationAsync(peer.GetStream(), token);
    await connecting;
    await using var stream = new RtmpStream(connection);
    await using var sibling = connection.CreateStream();
    if (connection.Uri != application || stream.Connection != connection || stream.State != RtmpStreamState.Idle)
        throw new InvalidDataException("Unexpected application or initial stream state.");
    var cancelled = new CancellationToken(canceled: true);
    Task[] starts = [stream.PlayAsync("cancelled", cancelled), stream.PublishAsync("cancelled", format, cancelled),
        stream.PublishAsync("cancelled", cancelled)];
    if (starts.Any(task => !task.IsCanceled) || stream.State != RtmpStreamState.Idle)
        throw new InvalidDataException("Pre-cancelled starts must return cancelled tasks without opening a stream.");

    async Task ExpectDeleteAsync(uint id)
    {
        if ((await Read(chunks, token)).Command is not ["deleteStream", _, _, double deleted] || deleted != id)
            throw new InvalidDataException($"Expected deletion of stream {id}.");
    }

    Task AcceptAsync(uint id, string action, string name, string? code) =>
        AcceptStreamAsync(chunks, id, action, name, code, token);

    // Keep the sibling playing throughout the retries and the switch to publishing.
    await VerifyTransactionsAsync(connection, sibling, chunks, token);

    var streamCodes = new ConcurrentQueue<string>();
    stream.StatusChanged += (_, _) => throw new InvalidOperationException("Subscriber failure.");
    stream.StatusChanged += (_, status) => streamCodes.Enqueue(status.Code);
    var denied = stream.PublishAsync("denied", format, token);
    await AcceptAsync(6, "publish", "denied", null);
    await ExpectFailureAsync<IOException>(() => denied, token);
    await ExpectDeleteAsync(6);
    if (!streamCodes.Contains("NetStream.Failed"))
        throw new InvalidDataException("An error without a code was ignored.");
    var rejected = stream.PlayAsync("missing", token);
    await AcceptAsync(2, "play", "missing", "NetStream.Play.StreamNotFound");
    await ExpectFailureAsync<IOException>(() => rejected, token);
    await stream.CloseAsync();
    await ExpectDeleteAsync(2);

    // Closing an outstanding createStream must not wait for a reply. Its late ID is reclaimed below.
    var interrupted = stream.PlayAsync("interrupted", token);
    double delayed = await ReadTransactionAsync(chunks, "createStream", token);
    if (stream.State != RtmpStreamState.Starting) throw new InvalidDataException("Missing starting state.");
    await Task.WhenAll(stream.CloseAsync(), stream.CloseAsync()).WaitAsync(token);
    await ExpectFailureAsync<OperationCanceledException>(() => interrupted, token);

    var playing = stream.PlayAsync("input", token);
    await AcceptAsync(3, "play", "input", "NetStream.Play.Start");
    await playing;
    var playback = stream.Completion;
    await Reply(chunks, 0, token, "_result", delayed, null, 4d);
    await ExpectDeleteAsync(4);
    await ExpectFailureAsync<InvalidOperationException>(() => stream.PublishAsync("busy", format, token), token);
    if (stream.State != RtmpStreamState.Playing || playback.IsCompleted)
        throw new InvalidDataException("A late response or concurrent publication stopped playback.");
    await VerifyIncomingDataAsync(connection, stream, chunks, 3, token);
    await chunks.WriteAsync(4, 8, 3, 0, new byte[] { 1 }, token);
    while (stream.GetStatistics().Total.AudioBytes == 0) await Task.Delay(10, token);
    await stream.CloseAsync();
    await ExpectDeleteAsync(3);
    if (!playback.IsCompletedSuccessfully || stream.State != RtmpStreamState.Idle)
        throw new InvalidDataException("Closing playback did not return the stream to idle.");

    var publishing = stream.PublishAsync("output", format, token);
    await AcceptAsync(5, "publish", "output", "NetStream.Publish.Start");
    await publishing;
    var publication = stream.Completion;
    if ((await Read(chunks, token)).Message is not { Type: 8, StreamId: 5 } ||
        stream.GetStatistics().Total.AudioUnits != 1 || stream.State != RtmpStreamState.Publishing ||
        publication == playback || publication.IsCompleted)
        throw new InvalidDataException("Reusing the stream did not start a fresh publication.");
    await stream.SendAsync("onCuePoint", ["cue", 12d], token);
    var data = await chunks.ReadAsync(token);
    if (data.Type != 18 || data.StreamId != 5 || RtmpAmf0.Decode(data.Payload) is not ["onCuePoint", "cue", 12d])
        throw new InvalidDataException("Expected an AMF0 data message on the publication.");
    await stream.CloseAsync();
    await ExpectDeleteAsync(5);
    var replay = stream.PlayAsync("replay", token);
    await AcceptAsync(7, "play", "replay", "NetStream.Play.Start");
    await replay;
    var ended = stream.Completion;
    await Reply(chunks, 7, token, "onStatus", 0d, null,
        new Dictionary<string, object?> { ["code"] = "NetStream.Play.Stop" });
    await ended.WaitAsync(token);
    await ExpectDeleteAsync(7);
    if (stream.State != RtmpStreamState.Idle || !streamCodes.Contains("NetStream.Play.Stop"))
        throw new InvalidDataException("A remote stop did not release the stream.");

    var conflicting = stream.PlayAsync("conflicting", token);
    await ReadStreamRequestAsync(chunks, 8, "play", "conflicting", token);
    await Reply(chunks, 8, token, "onStatus", 0d, null,
        new Dictionary<string, object?> { ["code"] = "NetStream.Play.Start", ["level"] = "error" });
    await ExpectFailureAsync<IOException>(() => conflicting, token);
    await ExpectDeleteAsync(8);
    var interruptedPlayback = stream.PlayAsync("interruptedPlayback", token);
    await AcceptAsync(9, "play", "interruptedPlayback", "NetStream.Play.Start");
    await interruptedPlayback;
    await Reply(chunks, 9, token, "onStatus", 0d, null, new Dictionary<string, object?> { ["level"] = "error" });
    await ExpectFailureAsync<IOException>(() => stream.Completion, token);
    await ExpectDeleteAsync(9);
    if (streamCodes.ToArray() is not [.., "NetStream.Play.Start", "NetStream.Play.Start", "NetStream.Failed"])
        throw new InvalidDataException("Missing or out-of-order playback statuses.");
    await stream.DisposeAsync();
    await ExpectFailureAsync<ObjectDisposedException>(() => stream.PlayAsync("disposed", token), token);
    if (stream.State != RtmpStreamState.Disposed || !publication.IsCompletedSuccessfully ||
        sibling.Completion.IsCompleted || !connection.IsConnected || !streamCodes.Contains("NetStream.Play.StreamNotFound") ||
        !streamCodes.Contains("NetStream.Play.Start") || !streamCodes.Contains("NetStream.Publish.Start"))
        throw new InvalidDataException($"Stream lifecycle or status delivery failed. Stream {stream.State}, " +
            $"publication {publication.Status}, sibling {sibling.Completion.Status}, connected {connection.IsConnected}, " +
            $"codes {string.Join(", ", streamCodes)}.", publication.Exception);

    var pending = connection.CallAsync("pending", null, token);
    await ReadTransactionAsync(chunks, "pending", token);
    await connection.CloseAsync();
    await ExpectFailureAsync<IOException>(() => pending, token);
    await sibling.Completion.WaitAsync(token);
    if (connection.IsConnected || !connectionCodes.Contains("NetConnection.Connect.Success") ||
        !connectionCodes.Contains("NetConnection.Connect.Closed"))
        throw new InvalidDataException("Missing connection status or incomplete shutdown.");
    Console.WriteLine("PASS: shared connection, reusable streams, RPCs, AMF0 data and status events.");
}

static async Task AcceptStreamAsync(RtmpChunks chunks, uint id, string action, string name, string? code, CancellationToken token)
{
    await ReadStreamRequestAsync(chunks, id, action, name, token);
    await Reply(chunks, id, token, "onStatus", 0d, null, code is null
        ? new Dictionary<string, object?> { ["level"] = "error", ["description"] = "denied" }
        : new Dictionary<string, object?> { ["code"] = code });
}

static async Task ReadStreamRequestAsync(RtmpChunks chunks, uint id, string action, string name, CancellationToken token)
{
    double transaction = await ReadTransactionAsync(chunks, "createStream", token);
    await Reply(chunks, 0, token, "_result", transaction, null, (double)id);
    var (message, fields) = await Read(chunks, token);
    if (message.StreamId != id || fields is not [string operation, _, null, string key, ..] ||
        operation != action || key != name)
        throw new InvalidDataException($"Expected {action} of {name} on stream {id}.");
}

static async Task<double> ReadTransactionAsync(RtmpChunks chunks, string name, CancellationToken token)
{
    var (message, fields) = await Read(chunks, token);
    if (message.StreamId != 0 || fields is not [string method, double id, null, ..] || method != name || id < 2)
        throw new InvalidDataException($"Expected {name}.");
    return id;
}

static async Task VerifyTransactionsAsync(RtmpConnection connection, RtmpStream sibling,
    RtmpChunks chunks, CancellationToken token)
{
    // Call and createStream share a transaction space. Deliver the three results in reverse order.
    var first = connection.CallAsync("echo", ["one", true], token);
    var (rpc, fields) = await Read(chunks, token);
    if (rpc.StreamId != 0 || fields is not ["echo", double firstId, null, "one", true])
        throw new InvalidDataException("Invalid AMF0 call.");
    var monitor = sibling.PlayAsync("monitor", token);
    double createId = await ReadTransactionAsync(chunks, "createStream", token);
    var second = connection.CallAsync("getCount", null, token);
    double secondId = await ReadTransactionAsync(chunks, "getCount", token);
    if (firstId == createId || firstId == secondId || createId == secondId)
        throw new InvalidDataException("Duplicate transaction ID.");
    await Reply(chunks, 0, token, "_result", secondId, null, 42d);
    await Reply(chunks, 0, token, "_result", createId, null, 1d);
    await Reply(chunks, 0, token, "_result", firstId, null, "one");
    if (await first.WaitAsync(token) is not "one" || await second.WaitAsync(token) is not 42d ||
        (await Read(chunks, token)).Command is not ["play", _, _, "monitor", ..])
        throw new InvalidDataException("Out-of-order results reached the wrong operation.");
    await Reply(chunks, 1, token, "onStatus", 0d, null,
        new Dictionary<string, object?> { ["code"] = "NetStream.Play.Start" });
    await monitor.WaitAsync(token);

    using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
    var abandoned = connection.CallAsync("abandon", null, cancel.Token);
    double oldId = await ReadTransactionAsync(chunks, "abandon", token);
    await cancel.CancelAsync();
    await ExpectFailureAsync<OperationCanceledException>(() => abandoned, token);
    var retry = connection.CallAsync("retry", null, token);
    double retryId = await ReadTransactionAsync(chunks, "retry", token);
    var unsupported = connection.CallAsync("getTime", null, token);
    double unsupportedId = await ReadTransactionAsync(chunks, "getTime", token);
    // AMF0 Date is a valid value outside this client's AMF subset. A late reply must
    // be ignored, and an active reply must fail only its own request.
    foreach (double target in new[] { oldId, unsupportedId })
    {
        byte[] response = [.. RtmpAmf0.Encode("_result", target, null), 11, .. new byte[10]];
        await chunks.WriteAsync(3, 20, 0, 0, response, token);
    }
    await ExpectFailureAsync<IOException>(() => unsupported, token);
    await Reply(chunks, 0, token, "_error", oldId, null, "late");
    await Reply(chunks, 0, token, "_result", retryId, null, true);
    if (await retry.WaitAsync(token) is not true || sibling.Completion.IsCompleted || !connection.IsConnected)
        throw new InvalidDataException("An unsupported or late RPC response affected another call or stream.");
    var rejected = connection.CallAsync("denied", null, token);
    double id = await ReadTransactionAsync(chunks, "denied", token);
    await Reply(chunks, 0, token, "_error", id, null, "denied");
    await ExpectFailureAsync<IOException>(() => rejected, token);
}

static async Task VerifyIncomingDataAsync(RtmpConnection connection, RtmpStream stream,
    RtmpChunks chunks, uint id, CancellationToken token)
{
    var metadata = new TaskCompletionSource<RtmpDataEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
    var cue = new TaskCompletionSource<RtmpDataEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
    var followup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var callbacks = new ConcurrentQueue<string>();
    var client = new TaskCompletionSource<RtmpDataEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
    var remote = new TaskCompletionSource<RtmpDataEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
    stream.DataReceived += (_, e) =>
    {
        callbacks.Enqueue(e.Name);
        if (e.Name == "onTextData") { followup.TrySetResult(); return; }
        if (e.Name == "onCuePoint") cue.TrySetResult(e);
        else metadata.TrySetResult(e);
    };
    stream.CommandReceived += (_, e) => client.TrySetResult(e);
    connection.CommandReceived += (_, e) => remote.TrySetResult(e);
    stream.TimestampReceived += (_, e) => callbacks.Enqueue($"timestamp {e.TimestampNanoseconds}");
    await chunks.WriteAsync(5, 18, id, 0, RtmpAmf0.Encode("@setDataFrame", "onMetaData",
        new Dictionary<string, object?> { ["width"] = 160d }), token);
    byte[] tag = RtmpAmf0.Encode("onCuePoint", "intro");
    // Both video tags count as traffic. Only track 0 emits a timestamp, relative
    // to the cue point. SequenceEnd requires no native decoder.
    byte[] aggregate = [
        18, 0, 0, (byte)tag.Length, 0, 0, 4, 0, 0, 0, 0, .. tag, 0, 0, 0, (byte)(11 + tag.Length),
        9, 0, 0, 12, 0, 0, 5, 0, 0, 0, 0, 0x97, 2, 0, 0, 3, 6, 2, .. "xxxx"u8, 7, 0, 0, 0, 23,
        9, 0, 0, 12, 0, 0, 9, 0, 0, 0, 0, 0x97, 2, 0, 0, 5, 6, 2, .. "av01"u8, 0, 0, 0, 0, 23];
    await chunks.WriteAsync(5, 22, id, 123, aggregate, token);
    await chunks.WriteAsync(5, 18, id, 124, RtmpAmf0.Encode("onTextData", "after"), token);
    await Reply(chunks, 0, token, "onPeer", 0d, null, "server");
    await Reply(chunks, id, token, "onPeer", 0d, null, "stream");
    await followup.Task.WaitAsync(token);
    if (callbacks.ToArray() is not ["onMetaData", "onCuePoint", "timestamp 128000005", "onTextData"] ||
        stream.GetStatistics().Total is not { VideoUnits: 2, VideoBytes: 24 })
        throw new InvalidDataException("Incorrect aggregate callback order, timestamp or media counters.");
    if (await metadata.Task.WaitAsync(token) is not { Name: "onMetaData", Arguments: [Dictionary<string, object?> map] } ||
        map["width"] is not 160d || await cue.Task.WaitAsync(token) is not { Arguments: ["intro"], Timestamp.TotalMilliseconds: 123 } ||
        await client.Task.WaitAsync(token) is not { Name: "onPeer", Arguments: ["stream"] } ||
        await remote.Task.WaitAsync(token) is not { Name: "onPeer", Arguments: ["server"] })
        throw new InvalidDataException("AMF0 data and commands were not routed independently.");
}

static async Task ExpectFailureAsync<T>(Func<Task> action, CancellationToken token) where T : Exception
{
    try { await action().WaitAsync(token); }
    catch (T) when (!token.IsCancellationRequested) { return; }
    throw new InvalidDataException($"Expected {typeof(T).Name}.");
}

static async Task VerifyEnhancedAsync(TcpListener listener, Uri application, CancellationToken token)
{
    byte[] opus = [.. "OpusHead"u8, 1, 2, 0, 0, 0x80, 0xbb, 0, 0, 0, 0, 0];
    byte[] vp9 = [2, 31, 0xa2, 9, 16, 9, 0, 0];
    var format = new StreamPublishFormat(new(VideoStreamCodec.Vp9, 160, 96, 30, vp9),
        new(AudioStreamCodec.Opus, 48000, 2, opus));
    var color = new RtmpColorInfo
    {
        ColorConfig = new RtmpColorConfig(10, 9, 16, 9),
        HdrCll = new RtmpHdrCll(400, 1000),
        HdrMdcv = new RtmpHdrMdcv(.708, .292, .17, .797, .131, .046, .3127, .329, 1000, .0005)
    };
    foreach (int flags in new[] { 0, 4, 8, 12 })
    {
        var info = new Dictionary<string, object?> { ["code"] = "NetConnection.Connect.Success" };
        bool negotiated = flags == 12;
        var server = new Dictionary<string, object?> { ["fmsVer"] = "test", ["videoFunction"] = 0 };
        if (flags != 0)
        {
            info["capsEx"] = flags;
            info["fourCcList"] = new[] { "vp09", "hvc1", "Opus" };
        }
        if (negotiated)
        {
            info.Remove("capsEx");
            server["capsEx"] = flags;
            info["videoFunction"] = 4;
            server["videoFourCcInfoMap"] = new Dictionary<string, object?> { ["vp09"] = 1, ["hvc1"] = 2, ["av01"] = 4 };
            info["audioFourCcInfoMap"] = new Dictionary<string, object?> { ["*"] = 4 };
        }
        await using var connection = new RtmpConnection();
        var connecting = connection.ConnectAsync(application, token);
        using var peer = await listener.AcceptTcpClientAsync(token);
        var chunks = await AcceptApplicationAsync(peer.GetStream(), token, info: info, checkEnhanced: true, server: server);
        await connecting;
        var caps = connection.ServerCapabilities;
        // A directional map overrides fourCcList. Encode-only HEVC cannot receive a publication.
        if (caps.SupportsModEx != ((flags & 4) != 0) || caps.SupportsNanosecondTimestamps != negotiated ||
            caps.SupportsVideoMetadata != negotiated || caps.CanReceive(VideoStreamCodec.Vp9) != (flags != 0) ||
            caps.CanReceive(VideoStreamCodec.Av1) != negotiated || caps.CanReceive(VideoStreamCodec.HevcAnnexB) != (flags is 4 or 8) ||
            caps.CanReceive(AudioStreamCodec.Opus) != (flags != 0) ||
            !negotiated && (!caps.CanReceive(VideoStreamCodec.H264AnnexB) || !caps.CanReceive(AudioStreamCodec.AacRaw)))
            throw new InvalidDataException("Incorrect codec direction, wildcard, timestamp or legacy fallback.");

        // An explicit encoded format must remain VP9/Opus even without capability information.
        await using var stream = connection.CreateStream();
        if (negotiated) stream.ColorInfo = color;
        var publishing = stream.PublishAsync("enhanced", format, token);
        await AcceptStreamAsync(chunks, 1, "publish", "enhanced", "NetStream.Publish.Start", token);
        await publishing;
        byte[]? metadata = null;
        bool gotAudio = false, gotVideo = false;
        for (int i = 0; i < (negotiated ? 3 : 2); i++)
        {
            var message = (await Read(chunks, token)).Message;
            if (message.Type == 8 && message.Payload.AsSpan().SequenceEqual((byte[])[0x90, .. "Opus"u8, .. opus]))
                gotAudio = true;
            else if (message.Type == 9 && message.Payload[0] == 0x84 && negotiated)
                metadata = message.Payload;
            else if (message.Type == 9 && (metadata != null) == negotiated &&
                message.Payload.AsSpan().SequenceEqual((byte[])[0x90, .. "vp09"u8, .. vp9]))
                gotVideo = true;
        }
        if (!gotAudio || !gotVideo) throw new InvalidDataException("Missing or out-of-order VP9/Opus sequence header.");
        await stream.SendVideoAsync(new(new byte[] { 0x42 }, TimeSpan.FromTicks(1_234_567))
            { IsKeyFrame = true, NanosecondRemainder = 89 }, token);
        await stream.SendAudioAsync(new(new byte[] { 0x43 }, TimeSpan.FromTicks(1_269_999))
            { NanosecondRemainder = 99 }, token);
        var video = (await Read(chunks, token)).Message;
        var audio = (await Read(chunks, token)).Message;
        // 123 ms + 456789 ns and 126 ms + 999999 ns. The modifier does not change RTMP time.
        byte[] videoHeader = negotiated ? [0x97, 2, 0x06, 0xf8, 0x55, 1] : [0x91];
        byte[] audioHeader = negotiated ? [0x97, 2, 0x0f, 0x42, 0x3f, 1] : [0x91];
        if (video is not { Type: 9, Timestamp: 123 } || audio is not { Type: 8, Timestamp: 126 } ||
            !video.Payload.AsSpan().SequenceEqual((byte[])[.. videoHeader, .. "vp09"u8, 0x42]) ||
            !audio.Payload.AsSpan().SequenceEqual((byte[])[.. audioHeader, .. "Opus"u8, 0x43]))
            throw new InvalidDataException("Incorrect timestamp modifier, packet type or payload.");
        if (!negotiated) continue;

        if (metadata == null || !metadata.AsSpan(1, 4).SequenceEqual("vp09"u8) ||
            RtmpAmf0.Decode(metadata.AsSpan(5)) is not ["colorInfo", Dictionary<string, object?> fields] ||
            fields["colorConfig"] is not Dictionary<string, object?> config || config["bitDepth"] is not 10d ||
            config["transferCharacteristics"] is not 16d || fields["hdrCll"] is not Dictionary<string, object?> cll ||
            cll["maxFall"] is not 400d || cll["maxCLL"] is not 1000d ||
            fields["hdrMdcv"] is not Dictionary<string, object?> mastering || mastering["whitePointX"] is not 0.3127d)
            throw new InvalidDataException("Incorrect HDR metadata frame.");
        await ExpectFailureAsync<ArgumentException>(() =>
            stream.SendColorInfoAsync(new RtmpColorInfo { HdrCll = new(100, double.NaN) }, token), token);
        await stream.SendColorInfoAsync(null, token);
        var reset = (await Read(chunks, token)).Message;
        if (reset.Type != 9 || !reset.Payload.AsSpan().SequenceEqual(
            (byte[])[0x84, .. "vp09"u8, .. RtmpAmf0.Encode("colorInfo"), 6]))
            throw new InvalidDataException("Expected an AMF0 Undefined color reset on the video track.");
        await stream.CloseAsync();
        if ((await Read(chunks, token)).Command is not ["deleteStream", _, _, 1d])
            throw new InvalidDataException("The enhanced publication did not close.");
        await VerifyEnhancedPlaybackAsync(stream, chunks, color, metadata, reset.Payload, token);
    }
    Console.WriteLine("PASS: codec capabilities, nanosecond ModEx and HDR metadata over RTMP.");
}

static async Task VerifyEnhancedPlaybackAsync(RtmpStream stream, RtmpChunks chunks, RtmpColorInfo color,
    byte[] metadata, byte[] reset, CancellationToken token)
{
    var received = new TaskCompletionSource<RtmpColorInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
    var replaced = new TaskCompletionSource<RtmpColorInfoEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
    var cleared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var stamps = new ConcurrentQueue<(bool Video, long Stamp, long Offset)>();
    stream.ColorInfoChanged += (_, e) =>
    {
        if (e.ColorInfo is { } value)
        {
            if (!received.TrySetResult(value)) replaced.TrySetResult(e);
        }
        else cleared.TrySetResult();
    };
    stream.TimestampReceived += (_, e) => stamps.Enqueue((e.IsVideo, e.TimestampMilliseconds, e.NanosecondOffset));
    var playing = stream.PlayAsync("enhanced", token);
    await AcceptStreamAsync(chunks, 2, "play", "enhanced", "NetStream.Play.Start", token);
    await playing;
    await chunks.WriteAsync(6, 9, 2, 0, metadata, token);
    if (await received.Task.WaitAsync(token) != color || stream.ReceivedColorInfo != color)
        throw new InvalidDataException("The received HDR metadata did not match the publication.");
    // Invalid optional metadata is ignored. A partial replacement must discard the previous HDR groups.
    await chunks.WriteAsync(6, 9, 2, 4, metadata[..^1], token);
    byte[] update = [0xd7, 2, 0, 0, 5, 4, .. "vp09"u8, .. RtmpAmf0.Encode("colorInfo",
        new Dictionary<string, object?> { ["colorConfig"] = new Dictionary<string, object?> { ["bitDepth"] = 8 } })];
    byte[] aggregate = [9, 0, 0, (byte)update.Length, 0, 0, 9, 0, 0, 0, 0, .. update,
        0, 0, 0, (byte)(update.Length + 11)];
    await chunks.WriteAsync(6, 22, 2, 6, aggregate, token);
    if (await replaced.Task.WaitAsync(token) is not { TimestampNanoseconds: 6_000_005,
            ColorInfo: { ColorConfig.BitDepth: 8, HdrCll: null, HdrMdcv: null } })
        throw new InvalidDataException("Incorrect aggregated color information or timestamp.");

    // Use SequenceEnd so these header checks require no native decoder. Chain an unknown
    // 256-byte modifier ahead of TimestampOffsetNano, including the 16-bit extended length.
    byte[] audio = [0x97, 0xff, 0, 0xff, .. new byte[256], 0x17, 2, 0x0f, 0x42, 0x3f, 2, .. "Opus"u8];
    byte[] video = [0x97, 2, 0, 0, 1, 2, .. "av01"u8];
    await chunks.WriteAsync(4, 8, 2, 8, audio, token);
    await chunks.WriteAsync(6, 9, 2, 9, video, token);
    await chunks.WriteAsync(6, 9, 2, 10, reset, token);
    await cleared.Task.WaitAsync(token);
    if (stream.ReceivedColorInfo != null || stamps.ToArray() is not [(true, 6, 5), (false, 8, 999999), (true, 9, 1)])
        throw new InvalidDataException("Chained ModEx, single-nanosecond precision or color reset failed.");

    byte[] invalid = [0x97, 2, 0x0f, 0x42, 0x40, 2, .. "Opus"u8]; // 1,000,000 ns
    await chunks.WriteAsync(4, 8, 2, 11, invalid, token);
    await ExpectFailureAsync<InvalidDataException>(() => stream.Completion, token);
}

static async Task VerifyEnhancedHeadersAsync(TcpListener listener, Uri application, StreamPublishFormat format,
    byte[] key, CancellationToken token)
{
    var info = new Dictionary<string, object?>
    {
        ["videoCodecs"] = 0, ["audioCodecs"] = 0,
        ["videoFourCcInfoMap"] = new Dictionary<string, object?> { ["avc1"] = 1 },
        ["audioFourCcInfoMap"] = new Dictionary<string, object?> { ["mp4a"] = 1 }
    };
    await using var connection = new RtmpConnection();
    var connecting = connection.ConnectAsync(application, token);
    using var peer = await listener.AcceptTcpClientAsync(token);
    var chunks = await AcceptApplicationAsync(peer.GetStream(), token, info: info);
    await connecting;
    if (!connection.ServerCapabilities.CanReceive(VideoStreamCodec.H264AnnexB) ||
        !connection.ServerCapabilities.CanReceive(AudioStreamCodec.AacRaw) ||
        connection.ServerCapabilities.SupportsNanosecondTimestamps)
        throw new InvalidDataException("Incorrect enhanced-only capabilities.");
    await using var stream = connection.CreateStream();
    var publishing = stream.PublishAsync("enhanced-only", format, token);
    await AcceptStreamAsync(chunks, 1, "publish", "enhanced-only", "NetStream.Publish.Start", token);
    await publishing;
    var pts = TimeSpan.FromTicks(1_234_567);
    await stream.SendVideoAsync(new(key, pts), token);
    await stream.SendAudioAsync(new(new byte[] { 42 }, pts), token);

    foreach (var (tag, header, codec) in new[] { (8, 0x90, "mp4a"), (9, 0x90, "avc1"),
        (9, 0x91, "avc1"), (8, 0x91, "mp4a") })
    {
        var message = (await Read(chunks, token)).Message;
        if (message.Type != tag || message.Payload[0] != header ||
            !message.Payload.AsSpan(1, 4).SequenceEqual(System.Text.Encoding.ASCII.GetBytes(codec)) ||
            header == 0x91 && message.Timestamp != 123)
            throw new InvalidDataException("Expected enhanced headers without ModEx.");
    }
    Console.WriteLine("PASS: enhanced-only AVC and AAC without ModEx.");
}

static async Task VerifyAvcRefreshAsync(TcpListener listener, Uri application, StreamPublishFormat format,
    byte[] key, CancellationToken token)
{
    await using var connection = new RtmpConnection();
    var connecting = connection.ConnectAsync(application, token);
    using var peer = await listener.AcceptTcpClientAsync(token);
    var chunks = await AcceptApplicationAsync(peer.GetStream(), token);
    await connecting;
    await using var stream = connection.CreateStream();
    var publishing = stream.PublishAsync("refresh", format, token);
    await AcceptStreamAsync(chunks, 1, "publish", "refresh", "NetStream.Publish.Start", token);
    await publishing;
    if ((await Read(chunks, token)).Message.Type != 8) throw new InvalidDataException("Missing AAC header.");

    var changedSps = key.ToArray();
    changedSps[6] = 40;
    var changedPps = changedSps.ToArray();
    changedPps[11] = 2;
    foreach (var (sample, time, refresh) in new[] {
        (key, 100u, true), (key, 200u, false), (changedSps, 300u, true),
        (changedPps, 400u, true), (changedPps, 500u, false) })
    {
        await stream.SendVideoAsync(new(sample, TimeSpan.FromMilliseconds(time)), token);
        var video = (await Read(chunks, token)).Message;
        if (refresh)
        {
            if (video.Type != 9 || video.Timestamp != (time == 100 ? 0 : time) ||
                video.Payload is not [0x17, 0, ..] || video.Payload[8] != sample[6] || video.Payload[^1] != sample[11])
                throw new InvalidDataException("Missing or mistimed updated AVC configuration.");
            video = (await Read(chunks, token)).Message;
        }
        if (video.Type != 9 || video.Timestamp != time || video.Payload is not [0x17, 1, ..])
            throw new InvalidDataException("Repeated AVC configuration or missing IDR.");
    }
    Console.WriteLine("PASS: changed AVC parameter sets precede their IDR at its timestamp.");
}

static async Task VerifyAggregateAsync(TcpListener listener, Uri application, bool waitForPlayStart,
    CancellationToken token, bool hlg = false)
{
    await using var input = StreamSessionFactory.CreatePlaybackSession($"{application}/aggregate",
        waitForRtmpPlayStart: waitForPlayStart, rtmpHlgPlayback: hlg,
        videoCodecs: hlg ? new VideoCodecRegistry { HlgDecoder = new HlgProbe() } : null);
    Task opening = input.ConnectAsync(token);
    // Surface startup failures instead of waiting for a peer that will never connect.
    var accepting = listener.AcceptTcpClientAsync(token).AsTask();
    await Task.WhenAny(opening, accepting).Unwrap();
    using var peer = await accepting;
    var chunks = await AcceptApplicationAsync(peer.GetStream(), token, expectHlg: hlg);
    if ((await Read(chunks, token)).Command is not ["createStream", double transaction, ..])
        throw new InvalidDataException("Expected createStream.");
    await Reply(chunks, 0, token, "_result", transaction, null, 1d);
    if ((await Read(chunks, token)).Command is not ["play", _, _, "aggregate", ..])
        throw new InvalidDataException("Expected play.");
    if (waitForPlayStart)
    {
        if (opening.IsCompleted) throw new InvalidOperationException("Default playback did not wait for media.");
    }
    else
        await opening.WaitAsync(TimeSpan.FromSeconds(3), token);
    // No Play.Start. A shorter second aggregate must not include a stale sub-tag.
    await chunks.SetSendSizeAsync(16, token);
    byte[] aggregate = [8, 0, 0, 2, 0, 0, 0, 0, 0, 0, 0, 0xaf, 0, 0, 0, 0, 13];
    await chunks.WriteAsync(4, 22, 1, 0, (byte[])[.. aggregate, .. aggregate], token);
    await opening.WaitAsync(TimeSpan.FromSeconds(4), token);
    await chunks.WriteAsync(4, 22, 1, 1, aggregate, token);
    await chunks.WriteAsync(2, 4, 0, 0, new byte[] { 0, 6, 1, 2, 3, 4 }, token);
    var pong = await chunks.ReadAsync(token);
    if (pong.Type != 4 || pong.Payload is not [0, 7, 1, 2, 3, 4] ||
        input.GetStatistics()?.Total is not { AudioUnits: 3, AudioBytes: 6 })
        throw new InvalidDataException("Invalid aggregate length or interleaved ping reply.");
    await input.CloseAsync(token);
}

static async Task<RtmpChunks> AcceptApplicationAsync(NetworkStream socket, CancellationToken token,
    string result = "_result", Dictionary<string, object?>? info = null, bool checkEnhanced = false,
    Dictionary<string, object?>? server = null, bool? expectHlg = null)
{
    byte[] hello = new byte[1537], reply = new byte[3073];
    await socket.ReadExactlyAsync(hello, token);
    reply[0] = 3;
    hello.AsSpan(1).CopyTo(reply.AsSpan(1537));
    await socket.WriteAsync(reply, token);
    await socket.ReadExactlyAsync(hello.AsMemory(0, 1536), token);
    var chunks = new RtmpChunks(socket);

    var connect = await Read(chunks, token);
    if (connect.Command is not ["connect", 1d, Dictionary<string, object?> properties, ..] ||
        properties["app"] is not "live")
        throw new InvalidDataException("Expected the RTMP application connection.");
    if (checkEnhanced && (properties.GetValueOrDefault("capsEx") is not double caps || ((int)caps & 12) != 12 ||
        properties.GetValueOrDefault("videoFunction") is not double video || ((int)video & 4) == 0))
        throw new InvalidDataException("The client did not advertise timestamp modifiers and video metadata.");
    if (expectHlg.HasValue && (properties.GetValueOrDefault("videoFunction") is not double flags ||
        ((int)flags & 6) != (expectHlg.Value ? 6 : 4)))
        throw new InvalidDataException("The playback client advertised incorrect HDR or metadata support.");
    await Reply(chunks, 0, token, result, 1d, server, info ?? new Dictionary<string, object?>());
    return chunks;
}

static async Task RunServerAsync(TcpListener listener, TaskCompletionSource abandonedReceived,
    Task sendLateResult, CancellationToken token)
{
    using var peer = await listener.AcceptTcpClientAsync(token);
    var socket = peer.GetStream();
    var chunks = await AcceptApplicationAsync(socket, token);
    var first = await Read(chunks, token);
    var second = await Read(chunks, token);
    if (first.Command is not ["createStream", double createFirst, ..] ||
        second.Command is not ["createStream", double createSecond, ..] || createFirst == createSecond)
        throw new InvalidDataException("Expected two distinct createStream transactions.");
    await Reply(chunks, 0, token, "_result", createSecond, null, 7d);
    await Reply(chunks, 0, token, "_result", createFirst, null, 11d);

    uint publishing = 0, playing = 0;
    while (publishing == 0 || playing == 0)
    {
        var next = await Read(chunks, token);
        switch (next.Command)
        {
            case ["publish", _, _, "camera", "live"]:
                publishing = next.Message.StreamId;
                await Reply(chunks, publishing, token, "onStatus", 0d, null,
                    new Dictionary<string, object?> { ["code"] = "NetStream.Publish.Start" });
                break;
            case ["play", _, _, "monitor", ..]:
                playing = next.Message.StreamId;
                // Some relays begin delivering media without Play.Start.
                break;
        }
    }
    if (publishing != 11 || playing != 7)
        throw new InvalidDataException("createStream results must be matched by transaction ID.");
    await chunks.WriteAsync(4, 8, publishing, 0, new byte[] { 1, 2, 3 }, token);
    await chunks.WriteAsync(4, 8, playing, 0, new byte[] { 1 }, token);

    double third;
    while (true)
    {
        var next = await Read(chunks, token);
        if (next.Command is ["createStream", double transaction, ..])
        {
            third = transaction;
            break;
        }
    }
    using var batch = new MemoryStream();
    var batchedChunks = new RtmpChunks(batch);
    await Reply(batchedChunks, 0, token, "_result", third, null, 17d);
    await Reply(batchedChunks, 0, token, "deleteStream", 0d, null, 17d);
    await socket.WriteAsync(batch.ToArray(), token);

    while (true)
    {
        var next = await Read(chunks, token);
        if (next.Command is ["createStream", double transaction, ..])
        {
            abandonedReceived.TrySetResult();
            await sendLateResult.WaitAsync(token);
            await Reply(chunks, 0, token, "_result", transaction, null, 19d);
            break;
        }
    }

    bool closedPlayback = false, continuedPublishing = false, reclaimed = false, closedPublisher = false;
    List<uint> videoTimes = [], audioTimes = [];
    while (!closedPublisher || !reclaimed)
    {
        var next = await Read(chunks, token);
        if (next.Command is ["deleteStream", _, _, double id, ..])
        {
            if (id == playing)
                closedPlayback = true;
            if (id == publishing)
                closedPublisher = true;
            if (id == 19d)
                reclaimed = true;
        }
        if (!closedPublisher && next.Message.StreamId == publishing && next.Message.Payload is [_, 1, ..])
        {
            if (next.Message.Type == 8)
            {
                continuedPublishing = closedPlayback;
                audioTimes.Add(next.Message.Timestamp);
            }
            if (next.Message.Type == 9)
                videoTimes.Add(next.Message.Timestamp);
        }
    }
    const uint delay = 16 * 67;
    if (!videoTimes.SequenceEqual(Enumerable.Range(0, 34).Select(i => (uint)i * 67)) ||
        !audioTimes.SequenceEqual([delay, 2225u + delay]))
        throw new InvalidDataException("Expected all reordered video and audio before deleteStream.");
    if (!continuedPublishing)
        throw new InvalidDataException("Expected publication to continue after deleting playback.");
}

static async Task<(RtmpChunks.Message Message, List<object?>? Command)> Read(RtmpChunks chunks, CancellationToken token)
{
    while (true)
    {
        var message = await chunks.ReadAsync(token);
        if (message.Type == 1 && message.Payload.Length == 4)
            chunks.SetReceiveSize(BinaryPrimitives.ReadUInt32BigEndian(message.Payload));
        else if (message.Type is 8 or 9 or 20)
            return (message, message.Type == 20 ? RtmpAmf0.Decode(message.Payload) : null);
    }
}

static Task Reply(RtmpChunks chunks, uint id, CancellationToken token, params object?[] fields) =>
    chunks.WriteAsync(3, 20, id, 0, RtmpAmf0.Encode(fields), token);

static async Task VerifyBlockedWriteAsync(CancellationToken cancellation)
{
    using var socket = new BlockingWriteStream();
    var chunks = new RtmpChunks(socket, writeTimeout: TimeSpan.FromMilliseconds(750));
    Task sending = chunks.WriteAsync(4, 8, 1, 0, new byte[] { 1 }, cancellation);
    await socket.Started.Task.WaitAsync(cancellation);
    using var waiting = new CancellationTokenSource();
    Task queued = chunks.WriteAsync(4, 8, 2, 0, new byte[] { 2 }, cancellation, waiting.Token, abortOnSendCancellation: true);
    await waiting.CancelAsync();
    try
    {
        await queued;
        throw new InvalidOperationException("The queued write ignored cancellation.");
    }
    catch (OperationCanceledException) when (waiting.IsCancellationRequested) { }
    try
    {
        await sending;
        throw new InvalidOperationException("The in-progress write had no deadline.");
    }
    catch (IOException) when (socket.Disposed) { }
}

static async Task VerifyIsolatedWriteCancellationAsync(CancellationToken lifetime)
{
    using var socket = new BlockingWriteStream();
    using var sibling = new MemoryStream();
    using var deadline = new CancellationTokenSource();
    var chunks = new RtmpChunks(socket, writeTimeout: TimeSpan.FromSeconds(5));
    var healthy = new RtmpChunks(sibling);
    var stalled = chunks.WriteAsync(4, 8, 1, 0, new byte[] { 1 }, lifetime, deadline.Token, abortOnSendCancellation: true);
    await socket.Started.Task.WaitAsync(lifetime);
    await deadline.CancelAsync();
    try
    {
        await stalled.WaitAsync(TimeSpan.FromSeconds(1), lifetime);
        throw new InvalidDataException("The stalled connection ignored the caller deadline.");
    }
    catch (OperationCanceledException) when (deadline.IsCancellationRequested && socket.Disposed) { }
    await healthy.WriteAsync(4, 8, 1, 0, new byte[] { 2 }, lifetime);
    if (sibling.Length == 0)
        throw new InvalidDataException("Cancelling the stalled write interrupted a healthy connection.");
}

static async Task VerifyConnectionWriteCancellationAsync(StreamPublishFormat format, bool dedicated, CancellationToken token)
{
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Server.ReceiveBufferSize = 4096;
    listener.Start();
    var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    Task peer = ReadAfterResumeAsync(listener, resume.Task, dedicated, token);
    await using var connection = new RtmpConnection { AbortConnectionOnSendCancellation = dedicated };
    await connection.ConnectAsync(new Uri($"rtmp://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/live"), token);
    await using var publication = connection.CreateStream();
    await publication.PublishAsync("stalled", format, token);

    try
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        long start = connection.GetTransportStatistics()!.Value.BytesSent;
        Task send = publication.SendAudioAsync(new(new byte[8 * 1024 * 1024], TimeSpan.FromMilliseconds(20)), deadline.Token);
        while (connection.GetTransportStatistics()!.Value.BytesSent <= start && !send.IsCompleted)
            await Task.Delay(10, token);
        if (send.IsCompleted)
            throw new InvalidDataException("The peer did not create backpressure.");
        await deadline.CancelAsync();
        if (dedicated)
        {
            try
            {
                await send.WaitAsync(TimeSpan.FromSeconds(2), token);
                throw new InvalidDataException("The dedicated connection ignored cancellation.");
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested && !token.IsCancellationRequested) { }
            await connection.Completion.WaitAsync(TimeSpan.FromSeconds(2), token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (connection.IsConnected)
                throw new InvalidDataException("A partial write left the connection reusable.");
        }
        else
        {
            resume.TrySetResult();
            await send.WaitAsync(token);
            if (!connection.IsConnected)
                throw new InvalidDataException("Default cancellation closed the shared connection.");
        }
    }
    finally
    {
        resume.TrySetResult();
        await publication.DisposeAsync();
        await connection.DisposeAsync();
        await peer.WaitAsync(token);
    }
}

static async Task ReadAfterResumeAsync(TcpListener listener, Task resume, bool dedicated, CancellationToken token)
{
    using var peer = await listener.AcceptTcpClientAsync(token);
    using var socket = peer.GetStream();
    byte[] hello = new byte[1537], reply = new byte[3073];
    await socket.ReadExactlyAsync(hello, token);
    reply[0] = 3;
    hello.AsSpan(1).CopyTo(reply.AsSpan(1537));
    await socket.WriteAsync(reply, token);
    await socket.ReadExactlyAsync(hello.AsMemory(0, 1536), token);
    var chunks = new RtmpChunks(socket);
    await Read(chunks, token);
    await Reply(chunks, 0, token, "_result", 1d, null, new Dictionary<string, object?>());
    var (_, command) = await Read(chunks, token);
    if (command is not ["createStream", double transaction, ..])
        throw new InvalidDataException("Expected a stream for the blocked-write test.");
    await Reply(chunks, 0, token, "_result", transaction, null, 1d);
    await Read(chunks, token);
    await Reply(chunks, 1, token, "onStatus", 0d, null,
        new Dictionary<string, object?> { ["code"] = "NetStream.Publish.Start" });
    await resume.WaitAsync(token);
    if (dedicated)
        return;
    byte[] buffer = new byte[16 * 1024];
    long bytes = 0;
    int read;
    while ((read = await socket.ReadAsync(buffer, token)) != 0)
        bytes += read;
    if (bytes < 8 * 1024 * 1024)
        throw new InvalidDataException("The shared connection sent an incomplete media message.");
}

sealed class HlgProbe : IVideoDecoderFactory
{
    public string Identifier => "rtmp-hlg-probe";
    public IReadOnlyCollection<VideoStreamCodec> Codecs => [VideoStreamCodec.HevcAnnexB, VideoStreamCodec.Av1];
    public bool IsAvailable(VideoStreamCodec codec) => Codecs.Contains(codec);
    public IVideoDecoder Create(VideoStreamCodec codec, VideoDecoderOutput output) =>
        throw new InvalidOperationException("The connection probe should not decode any pictures.");
}

sealed class BlockingWriteStream : MemoryStream
{
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public bool Disposed { get; private set; }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Started.TrySetResult();
        return new(Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken));
    }

    protected override void Dispose(bool disposing)
    {
        Disposed = true;
        base.Dispose(disposing);
    }
}
