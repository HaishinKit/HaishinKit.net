using System.Threading.Channels;
using HaishinKit.Playback;
using HaishinKit.Mixer.Screens;
using Publication = HaishinKit.Streaming.Rtmp.RtmpStreamSession;

namespace HaishinKit.Streaming.Rtmp;

/// <summary>Readiness of the decoded RTMP playback buffers.</summary>
public enum RtmpPlaybackState { WaitingForMedia, Buffering, Playing }

/// <summary>Lifecycle of a logical stream, independent of playback buffer readiness.</summary>
public enum RtmpStreamState
{
    /// <summary>Available for a new publication or playback on a connected application.</summary>
    Idle,
    /// <summary>Preparing encoders or waiting for the server to accept the stream.</summary>
    Starting,
    /// <summary>Playback has started. Check RtmpStream.PlaybackState for decoded media readiness.</summary>
    Playing,
    /// <summary>The server has accepted the publication.</summary>
    Publishing,
    /// <summary>Stopping the current operation and releasing its server stream ID.</summary>
    Closing,
    /// <summary>This object has been permanently released.</summary>
    Disposed
}

/// <summary>Publishes or plays one named stream at a time on a caller-owned RTMP connection.</summary>
/// <remarks>Use separate instances for concurrent operations when the server supports them.
/// Await CloseAsync before changing names or directions. DisposeAsync permanently releases this
/// instance. Neither operation closes the parent connection or sibling streams.</remarks>
public sealed partial class RtmpStream : IStreamPlayback, IBufferedPlayback, IConnectionStatisticsSource, IPlaybackPolicy
{
    PlaybackCatchUpPolicy IPlaybackPolicy.CatchUpPolicy => PlaybackCatchUpPolicy.RepeatedPausedVideo;

    /// <summary>Video track to decode. Zero selects the default, including untagged video.</summary>
    public byte VideoTrackId
    {
        get { lock (gate) return field; }
        set { lock (gate) { RequireIdle(); field = value; } }
    }

    /// <summary>Audio track to decode. Zero selects the default, including untagged audio.</summary>
    public byte AudioTrackId
    {
        get { lock (gate) return field; }
        set { lock (gate) { RequireIdle(); field = value; } }
    }

    private readonly DecodedMediaPlayback playback = new(48000, 2, TimeProvider.System);
    private readonly object gate = new();
    private readonly RtmpMediaEvents mediaEvents = new();
    private RtmpColorInfo? colorInfo;
    private volatile MediaTrafficCounter traffic = new();
    private volatile RtmpStreamState state;
    private volatile Attempt? current;
    private Task completion = Task.CompletedTask;
    private bool disposed;

    // A late write, createStream reply or cancellation must only ever target its own route.
    private sealed class Attempt(Route route)
    {
        public Route Route { get; } = route;
        public Publication? Sender { get; init; }
        public RtmpMixerPublication? MixerOutput { get; init; }
        public SemaphoreSlim SendGate { get; } = new(1, 1);
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Stop { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>Creates an idle logical stream. Its server ID is requested at play or publish time.</summary>
    /// <param name="connection">A connected RTMP(S) application. The caller owns its lifetime.</param>
    /// <exception cref="InvalidOperationException">The application is not connected.</exception>
    public RtmpStream(RtmpConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (!connection.IsConnected)
            throw new InvalidOperationException("Connect to the RTMP application first.");
        Connection = connection;
    }

    /// <summary>The application connection shared by this stream and its siblings.</summary>
    public RtmpConnection Connection { get; }

    /// <summary>Reports the lifecycle of this instance, including startup and cleanup.</summary>
    public RtmpStreamState State => state;

    /// <summary>Completion of the current or last operation, including cleanup and any runtime error.</summary>
    /// <remarks>Read after awaiting PlayAsync or PublishAsync. A new task is created for each start.
    /// Startup failures are reported by the start method.</remarks>
    public Task Completion => Volatile.Read(ref completion);

    /// <summary>Reports server status codes, including start, stop and rejection notifications.</summary>
    /// <remarks>Handlers run on the connection reader. Return promptly and marshal UI work to the UI thread.</remarks>
    public event EventHandler<RtmpStatusEventArgs>? StatusChanged;

    /// <summary>Receives AMF data callbacks such as onMetaData and onCuePoint.</summary>
    /// <remarks>Playback delivers standalone and aggregated data in order on the decoder worker.
    /// Publications use the connection reader. Return promptly. Unsupported encodings are ignored.</remarks>
    public event EventHandler<RtmpDataEventArgs>? DataReceived;

    /// <summary>Receives custom AMF commands addressed to this stream. Return promptly on the reader thread.</summary>
    public event EventHandler<RtmpDataEventArgs>? CommandReceived;

    /// <summary>Optional initial color metadata for each publication. Set while idle.</summary>
    /// <remarks>Requires a peer that accepts Enhanced RTMP video metadata. The caller is responsible
    /// for matching the source pixels and encoded signal. This setting does not enable HDR encoding.</remarks>
    public RtmpColorInfo? ColorInfo
    {
        get { lock (gate) return colorInfo; }
        set { lock (gate) { RequireIdle(); colorInfo = value; } }
    }

    /// <summary>Latest metadata on this playback, or null at start and after a reset or close.</summary>
    public RtmpColorInfo? ReceivedColorInfo => mediaEvents.ColorInfo;

    /// <summary>Receives color updates and resets on the decoder worker before the next picture.</summary>
    public event EventHandler<RtmpColorInfoEventArgs>? ColorInfoChanged
    {
        add => mediaEvents.ColorInfoChanged += value;
        remove => mediaEvents.ColorInfoChanged -= value;
    }

    /// <summary>Reports the exact timestamp of each tag carrying a nanosecond offset on the decoder worker.</summary>
    public event EventHandler<RtmpTimestampEventArgs>? TimestampReceived
    {
        add => mediaEvents.TimestampReceived += value;
        remove => mediaEvents.TimestampReceived -= value;
    }

    /// <summary>Reports the decoded playback scheduler's readiness.</summary>
    /// <remarks>Playback starts once both tracks are buffered. It buffers again when the
    /// playback clock reaches the end of both buffered tracks.</remarks>
    public RtmpPlaybackState PlaybackState
    {
        get
        {
            var (hasMedia, buffering) = playback.GetReadiness();
            return !hasMedia ? RtmpPlaybackState.WaitingForMedia :
                buffering ? RtmpPlaybackState.Buffering : RtmpPlaybackState.Playing;
        }
    }

    /// <summary>Optional decoded media observer retained across playback attempts.</summary>
    public IStreamPlaybackObserver? PlaybackObserver
    {
        get => playback.Observer;
        set => playback.Observer = value;
    }

    /// <summary>Publishes the timed NV12 and PCM output of the mixer bound with MediaMixer.AddOutput.</summary>
    /// <param name="name">Stream name relative to the connected application.</param>
    /// <param name="cancellation">Cancels startup only. Use CloseAsync to stop a running publication.</param>
    /// <remarks>The host drives the mixer. A dedicated encoder worker copies up to 40 pending packets.
    /// Overflow fails this publication and is reported through Completion.</remarks>
    public Task PublishAsync(string name, CancellationToken cancellation = default) =>
        StartAsync(name, playing: false, null, cancellation);

    /// <summary>Publishes caller-encoded samples under a stream name within the connected application.</summary>
    /// <param name="name">The stream name, without the application URL.</param>
    /// <param name="format">Encoded media format and decoder configuration. Mixer settings are ignored.</param>
    /// <param name="cancellation">Cancels startup only.</param>
    public Task PublishAsync(string name, StreamPublishFormat format, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(format);
        return StartAsync(name, playing: false, format, cancellation);
    }

    /// <summary>Plays a stream within the connected application until stopped or disconnected.</summary>
    /// <param name="name">Stream name relative to the application.</param>
    /// <param name="cancellation">Cancels startup only.</param>
    /// <returns>A task completing on Play.Start or the first media message.</returns>
    public Task PlayAsync(string name, CancellationToken cancellation = default) =>
        StartAsync(name, playing: true, null, cancellation);

    private void RequireIdle()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (current != null)
            throw new InvalidOperationException("Await CloseAsync before reusing the RTMP stream.");
    }

    private async Task StartAsync(string name, bool playing, StreamPublishFormat? format, CancellationToken cancellation)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name.Contains(char.MinValue))
            throw new ArgumentException("The RTMP stream name cannot contain NUL.", nameof(name));
        cancellation.ThrowIfCancellationRequested();

        Attempt attempt;
        lock (gate)
        {
            RequireIdle();
            if (!Connection.IsConnected)
                throw new InvalidOperationException("The RTMP connection is closed.");
            var counters = new MediaTrafficCounter();
            var route = new Route(this, name, playing, counters);
            attempt = new(route)
            {
                Sender = format != null ? new Publication(route) { ColorInfo = colorInfo } : null,
                MixerOutput = !playing && format == null ? CreateMixerPublication(route) : null
            };
            traffic = counters;
            current = attempt;
            Volatile.Write(ref completion, attempt.Finished.Task);
            state = RtmpStreamState.Starting;
        }
        _ = RunAsync(attempt, name, playing, format, cancellation);
        await attempt.Started.Task.ConfigureAwait(false);
    }

    private async Task RunAsync(Attempt attempt, string name, bool playing, StreamPublishFormat? format,
        CancellationToken cancellation)
    {
        using var decoderStop = new CancellationTokenSource();
        bool started = false;
        Task worker = Task.CompletedTask;
        Exception? failure = null;
        Exception? closeError = null;
        try
        {
            using (var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
            {
                Task opening = playing
                    ? Connection.OpenAsync(attempt.Route, name, true, startup.Token)
                    : attempt.MixerOutput?.StartAsync(startup.Token)
                        ?? attempt.Sender!.PublishAsync(format!, startup.Token);
                if (await Task.WhenAny(opening, attempt.Stop.Task).ConfigureAwait(false) != opening)
                    await startup.CancelAsync().ConfigureAwait(false);
                await opening.ConfigureAwait(false);
                startup.Token.ThrowIfCancellationRequested();
            }

            lock (gate)
            {
                if (attempt.Stop.Task.IsCompleted) throw new OperationCanceledException();
                worker = playing ? Task.Run(() => Decode(attempt.Route, decoderStop.Token))
                    : attempt.MixerOutput?.Completion ?? attempt.Sender!.Completion;
                state = playing ? RtmpStreamState.Playing : RtmpStreamState.Publishing;
                started = true;
                attempt.Started.TrySetResult();
            }
            await Task.WhenAny(worker, attempt.Stop.Task).ConfigureAwait(false);
        }
        catch (Exception error) { failure = error; }

        lock (gate) state = RtmpStreamState.Closing;
        await attempt.SendGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (playing && !worker.IsCompleted)
                await decoderStop.CancelAsync().ConfigureAwait(false);
            if (attempt.MixerOutput is { } output)
            {
                output.Drain();
                await output.Completion.ConfigureAwait(false);
            }
            else if (attempt.Sender is { } sender && started)
                await sender.CloseAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            // Transport failures are reported on Completion. Keep explicit drain failures visible to CloseAsync.
            if (started && attempt.Stop.Task.IsCompleted) closeError = error;
            failure ??= error;
        }
        finally
        {
            attempt.Sender?.Dispose();
            attempt.SendGate.Release();
        }
        try { await Connection.CloseStreamAsync(attempt.Route).ConfigureAwait(false); }
        catch (Exception error) { closeError ??= error; }
        try { await worker.ConfigureAwait(false); }
        catch (Exception error) { failure ??= error; }

        lock (gate)
        {
            current = null;
            state = disposed ? RtmpStreamState.Disposed : RtmpStreamState.Idle;
            if (started && (failure ?? closeError) is { } error)
                attempt.Finished.TrySetException(error);
            else
                attempt.Finished.TrySetResult();
            if (closeError != null)
                attempt.Closed.TrySetException(closeError);
            else
                attempt.Closed.TrySetResult();
            if (!started)
            {
                if (failure is OperationCanceledException cancelled)
                    attempt.Started.TrySetCanceled(cancelled.CancellationToken);
                else
                    attempt.Started.TrySetException(failure!);
            }
        }
    }

    private void Decode(Route source, CancellationToken cancellation)
    {
        try
        {
            using var decoder = new RtmpMediaDecoder(playback, source.CountMedia)
            {
                VideoTrackId = VideoTrackId,
                AudioTrackId = AudioTrackId,
                Cancellation = cancellation,
                TimestampReceived = (video, stamp, nanos) => mediaEvents.OnTimestamp(this, video, stamp, nanos),
                ColorInfoChanged = (info, stamp, nanos) => mediaEvents.OnColor(this, info, stamp, nanos),
                AggregateData = ReceiveData
            };
            var reader = source.Media!.Reader;
            bool started = false;
            while (reader.WaitToReadAsync(cancellation).AsTask().GetAwaiter().GetResult())
            {
                cancellation.ThrowIfCancellationRequested();
                if (reader.TryRead(out var message))
                {
                    if (message.Type is 18 or 15)
                    {
                        ReceiveData(message.Type, message.Timestamp, message.Payload);
                        continue;
                    }
                    if (!started)
                    {
                        started = true;
                        playback.NotifyInputStarted();
                    }
                    decoder.Push(message);
                }
            }
            decoder.Drain(cancellation);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            source.Complete(error);
            throw;
        }
        finally
        {
            source.Complete();
            mediaEvents.ColorInfo = null;
            playback.Clear();
        }
    }

    /// <summary>Sends a caller-encoded video sample and reports whether a frame was sent.</summary>
    /// <remarks>Keep the sample alive until the task completes. Use the encoded-format PublishAsync overload.</remarks>
    public Task<bool> SendVideoAsync(StreamSample sample, CancellationToken cancellation = default) =>
        SendSampleAsync(sample, true, cancellation);

    /// <summary>Sends a caller-encoded audio sample. Keep it alive until the task completes.</summary>
    public Task SendAudioAsync(StreamSample sample, CancellationToken cancellation = default) =>
        SendSampleAsync(sample, false, cancellation);

    private async Task<bool> SendSampleAsync(StreamSample sample, bool video, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var attempt = current;
        if (attempt?.Sender is not { } sender || state != RtmpStreamState.Publishing)
            throw new InvalidOperationException("Start a caller-encoded RTMP publication first.");
        await attempt.SendGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            if (attempt != current || state != RtmpStreamState.Publishing)
                throw new InvalidOperationException("The RTMP publication has ended.");
            if (video) return await sender.SendVideoAsync(sample, cancellation).ConfigureAwait(false);
            await sender.SendAudioAsync(sample, cancellation).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException error) when (cancellation.IsCancellationRequested)
        {
            // Packetization may already have consumed a configuration or timing update.
            attempt.Route.Complete(new IOException("An in-progress media send was cancelled.", error));
            throw;
        }
        finally { attempt.SendGate.Release(); }
    }

    /// <summary>Sends an AMF0 data callback on the active publication at the latest media timestamp.</summary>
    /// <param name="handler">Nonempty callback name, for example onCuePoint.</param>
    /// <param name="arguments">AMF0 values supported by RtmpConnection.CallAsync, in wire order.</param>
    /// <param name="cancellation">Cancels queued writes. Connection policy applies after writing starts.</param>
    public Task SendAsync(string handler, IReadOnlyList<object?>? arguments = null, CancellationToken cancellation = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(handler);
        if (handler.Contains(char.MinValue))
            throw new ArgumentException("The callback name cannot contain NUL.", nameof(handler));
        return SendMessageAsync(18, _ => RtmpAmf0.Encode([handler, .. arguments ?? []]), cancellation);
    }

    /// <summary>Sends color metadata for subsequent pictures on the primary video track.</summary>
    /// <param name="info">Replacement color information, or null to reset the source color state.</param>
    /// <param name="cancellation">Cancels the queued write before transmission.</param>
    /// <remarks>Await before submitting affected video. Already buffered pictures can still be in flight.
    /// This operation leaves the initial ColorInfo for the next publication unchanged.</remarks>
    public Task SendColorInfoAsync(RtmpColorInfo? info, CancellationToken cancellation = default) =>
        SendMessageAsync(9, route => RtmpMultitrack.Wrap(
            RtmpVideoMetadata.Encode(route.VideoCodec, info), RtmpMultitrack.Video, 0, route.Multitrack), cancellation);

    private async Task SendMessageAsync(byte type, Func<Route, byte[]> encode, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var attempt = current;
        if (attempt == null || state != RtmpStreamState.Publishing)
            throw new InvalidOperationException("The RTMP stream is not publishing.");
        byte[] payload = encode(attempt.Route);
        await attempt.SendGate.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            if (attempt != current || state != RtmpStreamState.Publishing)
                throw new InvalidOperationException("The RTMP publication has ended.");
            await attempt.Route.SendMediaAsync(type, attempt.Route.Timestamp, payload, cancellation).ConfigureAwait(false);
        }
        finally { attempt.SendGate.Release(); }
    }

    /// <inheritdoc/>
    public ScreenFrame? GetVideo() => playback.ReadVideo();
    ScreenFrame? IBufferedPlayback.ReadVideo(PlaybackVideoReader reader) => playback.ReadVideo(reader);
    object? IBufferedPlayback.ReadVideoIdentity() => playback.ReadVideoIdentity();

    /// <inheritdoc/>
    public ScreenAudioFrame? GetAudio(long firstSample, int samplesPerChannel) =>
        playback.ReadAudio(firstSample, samplesPerChannel);

    /// <summary>Returns media counters for the current or last attempt. Starting a new operation resets them.</summary>
    public ConnectionStatistics GetStatistics(bool resetInterval = false) => traffic.Read(resetInterval);

    /// <summary>Stops the current operation and returns the stream to idle without closing the connection.</summary>
    /// <param name="cancellation">Limits the wait only. Cleanup continues even when the wait is cancelled.</param>
    /// <remarks>Stops pending starts, drains a healthy publication and clears decoded media.
    /// The mixer binding, codec settings, events and observer are retained for the next operation.</remarks>
    public Task CloseAsync(CancellationToken cancellation = default) => Stop(false).WaitAsync(cancellation);

    /// <summary>Permanently closes this stream and releases the mixer binding. Repeated disposal is safe.</summary>
    public ValueTask DisposeAsync() => new(Stop(true));

    private Task Stop(bool dispose)
    {
        lock (gate)
        {
            if (dispose)
            {
                disposed = true;
                mixer = null;
            }
            if (current == null)
            {
                if (disposed) state = RtmpStreamState.Disposed;
                return Task.CompletedTask;
            }
            state = RtmpStreamState.Closing;
            current.Stop.TrySetResult();
            return current.Closed.Task;
        }
    }

    private void ReceiveData(byte type, uint timestamp, ReadOnlySpan<byte> payload)
    {
        if (DataReceived == null) return;
        if (type == 15)
        {
            if (payload.IsEmpty || payload[0] != 0) return;
            payload = payload[1..];
        }
        List<object?> fields;
        try { fields = RtmpAmf0.Decode(payload); }
        catch (InvalidDataException) { return; }
        int index = fields is ["@setDataFrame", ..] ? 1 : 0;
        if (fields.Count > index && fields[index] is string name)
            RtmpDataEventArgs.Raise(this, DataReceived, name, fields[(index + 1)..].AsReadOnly(),
                TimeSpan.FromMilliseconds(timestamp));
    }

    internal sealed class Route(RtmpStream stream, string name, bool playing, MediaTrafficCounter traffic) : IRtmpPublication
    {
        private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly RtmpConnection connection = stream.Connection;
        private volatile RtmpStream? recipient = stream;
        private uint timestamp;
        public RtmpServerCapabilities ServerCapabilities => connection.ServerCapabilities;
        internal RtmpColorInfo? ColorInfo { get; } = stream.colorInfo;
        internal bool Multitrack { get; private set; }
        internal VideoStreamCodec VideoCodec { get; private set; }
        public uint Timestamp => Volatile.Read(ref timestamp);
        public Channel<RtmpChunks.Message>? Media { get; } = playing
            ? Channel.CreateBounded<RtmpChunks.Message>(new BoundedChannelOptions(64) { SingleReader = true })
            : null;
        public uint Id { get; set; }
        public Task Ready => ready.Task;
        public bool IsClosed => ended.Task.IsCompleted;
        internal bool ClosedNormally => ended.Task.IsCompletedSuccessfully;

        public void Receive(RtmpChunks.Message message, List<object?>? command)
        {
            if (recipient is not { } owner || owner.current?.Route != this || IsClosed) return;
            if (command is [string method, ..])
            {
                var status = method is "onStatus" or "_error"
                    ? RtmpStatusEventArgs.FromCommand(command,
                        method == "_error" || RtmpPublisher.StatusField(command, "level") == "error"
                            ? "NetStream.Failed" : null)
                    : null;
                if (status != null)
                    RtmpStatusEventArgs.Raise(owner, owner.StatusChanged, status);
                else if (method is not ("_result" or "_error" or "close" or "closeStream" or "deleteStream" or "onStatus"))
                    RtmpDataEventArgs.Raise(owner, owner.CommandReceived, method, command.Count > 3 ? command[3..].AsReadOnly() : []);
                string? code = status?.Code;
                if (code == (playing ? "NetStream.Play.Start" : "NetStream.Publish.Start"))
                    ready.TrySetResult();
                else if (method is "_error" || status?.Level == "error" ||
                    code is "NetStream.Publish.BadName" or "NetStream.Play.StreamNotFound" or "NetStream.Play.Failed")
                    Complete(new IOException($"RTMP stream rejected the operation ({code ?? "server error"})."));
                else if (method is "close" or "closeStream" or "deleteStream" ||
                    code is "NetStream.Play.Stop" or "NetStream.Play.Complete" or "NetStream.Unpublish.Success")
                    Complete();
            }
            else if (Media is not null && message.Type is 8 or 9 or 22 or 18 or 15)
            {
                if (message.Type is 18 or 15 && owner.DataReceived == null) return;
                if (!Media.Writer.TryWrite(message))
                    Complete(new IOException("The RTMP playback queue is full."));
                else if (message.Type is 8 or 9 or 22)
                    ready.TrySetResult();
            }
            else if (message.Type is 18 or 15)
                owner.ReceiveData(message.Type, message.Timestamp, message.Payload);
        }

        public void Complete(Exception? error = null)
        {
            // An abandoned createStream still needs its late ID reclaimed, but no callbacks.
            recipient = null;
            ready.TrySetException(error ?? new IOException("The RTMP stream closed before starting."));
            Media?.Writer.TryComplete(error);
            if (error is null || playing)
                ended.TrySetResult();
            else
                ended.TrySetException(error);
            _ = ready.Task.Exception;
            _ = ended.Task.Exception;
        }

        public void CountMedia(byte type, int bytes)
        {
            if (type is 8 or 9)
                traffic.Add(type == 9, bytes);
        }

        public ConnectionStatistics GetStatistics(bool resetInterval = false) => traffic.Read(resetInterval);

        public Task ConnectAsync(StreamPublishFormat format, CancellationToken cancellation)
        {
            ServerCapabilities.RequireMultitrack(format);
            Multitrack = format.IsMultitrack;
            VideoCodec = format.Video.Codec;
            return connection.OpenAsync(this, name, playing: false, cancellation);
        }

        public async Task ReceiveControlsAsync(CancellationToken cancellation)
        {
            try { await ended.Task.WaitAsync(cancellation).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ended.Task.IsCompleted)
            {
                // CloseStream completes the route before shutting down the control reader.
                // Its asynchronous continuation can lose the race against that cancellation.
                await ended.Task.ConfigureAwait(false);
            }
        }

        public async Task SendMediaAsync(byte type, uint timestamp, ReadOnlyMemory<byte> payload, CancellationToken cancellation)
        {
            if (ended.Task.IsCompleted)
            {
                await ended.Task.ConfigureAwait(false);
                throw new RtmpChunks.StreamClosedException();
            }
            await connection.SendAsync(this, type, timestamp, payload, cancellation).ConfigureAwait(false);
            if (type is 8 or 9) Volatile.Write(ref this.timestamp, timestamp);
            CountMedia(type, payload.Length);
        }

        public Task CloseStreamAsync(CancellationToken cancellation) => connection.CloseStreamAsync(this);

        public void Dispose() => Complete();
    }
}
