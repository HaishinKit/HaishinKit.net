using System.Runtime.CompilerServices;
using System.Threading.Channels;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using HaishinKit.Mixer.Screens;
using HaishinKit.Playback;
using HaishinKit.Streaming.WebRtc;

namespace HaishinKit.Streaming;

public enum StreamSessionMode { Publish, Playback }

public enum StreamSessionReadyState { Closed, Connecting, Open, Closing }

/// <summary>Media readiness within a playback session. A bound listener can remain open without a peer.</summary>
public enum StreamPlaybackState
{
    Stopped, Connecting, Listening, Connected, Buffering, Playing, Receiving, Reconnecting, Failed, Ended
}

public enum StreamSessionEventKind { ConnectionAttempt, PublishStarted, PlaybackStarted, SessionClosed }

/// <summary>An ordered lifecycle notification for a connection attempt.</summary>
public sealed class StreamSessionEvent(StreamSessionEventKind kind, long attempt,
    StreamSessionReadyState readyState, Exception? error = null) : EventArgs
{
    public StreamSessionEventKind Kind { get; } = kind;
    public long Attempt { get; } = attempt;
    public StreamSessionReadyState ReadyState { get; } = readyState;
    public Exception? Error { get; } = error;
}

/// <summary>Manages connection attempts for an encoded publisher or a decoded playback source.</summary>
/// <remarks>After an attempt closes, connect again to create a fresh transport. Event handlers run on the
/// lifecycle worker. Return promptly and do not block waiting for session operations from a handler.</remarks>
public sealed partial class StreamSession : IStreamPlayback, IBufferedPlayback
{
    private const int LifecycleHistoryCapacity = 16;
    private readonly object gate = new();
    private readonly Queue<StreamSessionEvent> lifecycleHistory = new(LifecycleHistoryCapacity);
    private readonly List<ChannelWriter<StreamSessionEvent>> lifecycleObservers = [];
    private readonly Func<IStreamSession>? createPublisher;
    private readonly StreamPublishFormat? format;
    private readonly Func<Action<IStreamPlayback>, Func<IStreamPlaybackObserver?>, Action<IPEndPoint, bool>, CancellationToken, Task<(IStreamPlayback Playback, Task Completion)>>? connectPlayback;
    private volatile StreamSessionReadyState state;
    private Attempt? current;
    private long attemptCount;
    private Task<Exception?> previousClosure = Task.FromResult<Exception?>(null);
    private Func<Task>? pendingCleanup;
    private Task<Exception?>? cleanupRetry;
    private bool disposed;
    private IStreamPlaybackObserver? playbackObserver;

    internal StreamSession(Func<IStreamSession> createPublisher, StreamPublishFormat format)
    {
        this.createPublisher = createPublisher;
        this.format = format.SnapshotTracks();
        Mode = StreamSessionMode.Publish;
    }

    internal StreamSession(Func<Action<IStreamPlayback>, Func<IStreamPlaybackObserver?>, Action<IPEndPoint, bool>, CancellationToken, Task<(IStreamPlayback, Task)>> connectPlayback,
        PlaybackCatchUpPolicy catchUpPolicy = PlaybackCatchUpPolicy.None)
    {
        CatchUpPolicy = catchUpPolicy;
        this.connectPlayback = connectPlayback;
        Mode = StreamSessionMode.Playback;
    }

    /// <summary>Optionally observes built-in RTMP, SRT, and WHEP decoder output. Set to null to detach.</summary>
    public IStreamPlaybackObserver? PlaybackObserver
    {
        get => Volatile.Read(ref playbackObserver);
        set
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                Volatile.Write(ref playbackObserver, value);
            }
        }
    }

    internal PlaybackCatchUpPolicy CatchUpPolicy { get; }
    private StreamPlaybackState lastPlaybackState;

    /// <summary>Reports the current playback transport state, including idle listeners and peer replacement.</summary>
    public StreamPlaybackState PlaybackState
    {
        get
        {
            lock (gate)
            {
                if (Mode != StreamSessionMode.Playback || disposed) return StreamPlaybackState.Stopped;
                if (current is null) return lastPlaybackState;
                if (current.Stop.Task.IsCompleted) return StreamPlaybackState.Stopped;
                if (state != StreamSessionReadyState.Open)
                    return state == StreamSessionReadyState.Closing ? StreamPlaybackState.Stopped :
                        current.ListenerBound
                            ? StreamPlaybackState.Listening : StreamPlaybackState.Connecting;
                return current.Playback switch
                {
                    IPlaybackStatus input => input.PlaybackState,
                    _ => StreamPlaybackState.Receiving
                };
            }
        }
    }

    public StreamSessionMode Mode { get; }
    public StreamSessionReadyState ReadyState => state;
    public bool IsConnected => state == StreamSessionReadyState.Open;

    /// <summary>The RTMP listener or native SRT local endpoint for the active attempt, when available.</summary>
    /// <remarks>Listeners report their bound port before accepting a peer.
    /// Other transports and attempts that are closing do not report an endpoint.</remarks>
    public IPEndPoint? LocalEndpoint
    {
        get
        {
            lock (gate)
            {
                var ready = ActiveEndpointTask();
                return ready is { IsCompletedSuccessfully: true } && ready.Result is { } endpoint
                    ? CopyEndpoint(endpoint) : null;
            }
        }
    }

    /// <summary>Waits for the current connection attempt to report its local endpoint.</summary>
    /// <remarks>Call after starting ConnectAsync, without awaiting ConnectAsync first when
    /// coordinating an SRT listener. Returns null if no attempt is active or it opens or
    /// closes without reporting an endpoint. Cancellation stops only this wait.</remarks>
    public async Task<IPEndPoint?> WaitForLocalEndpointAsync(CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        Task<IPEndPoint?>? ready;
        lock (gate)
            ready = ActiveEndpointTask();
        return ready is not null && await ready.WaitAsync(cancellation).ConfigureAwait(false) is { } endpoint
            ? CopyEndpoint(endpoint) : null;
    }

    private Task<IPEndPoint?>? ActiveEndpointTask() => !disposed && state != StreamSessionReadyState.Closing &&
        current is { } attempt && !attempt.Stop.Task.IsCompleted ? attempt.EndpointReady.Task : null;

    private static IPEndPoint CopyEndpoint(IPEndPoint endpoint) => new(
        endpoint.AddressFamily == AddressFamily.InterNetworkV6
            ? new IPAddress(endpoint.Address.GetAddressBytes(), endpoint.Address.ScopeId)
            : new IPAddress(endpoint.Address.GetAddressBytes()), endpoint.Port);

    /// <summary>Raised once per transition. Subscribe before connecting to observe the entire attempt.</summary>
    public event EventHandler<StreamSessionEvent>? LifecycleChanged;

    /// <summary>Returns up to 16 lifecycle events, oldest first, including events before subscription.</summary>
    /// <remarks>Subscribe first to combine the snapshot with live notifications. Deduplicate the overlap
    /// by attempt and event kind. The snapshot remains available after closing the session.</remarks>
    public IReadOnlyList<StreamSessionEvent> GetLifecycleHistory()
    {
        lock (gate)
            return lifecycleHistory.ToArray();
    }

    /// <summary>Replays the last 16 lifecycle events and then observes live events.</summary>
    /// <remarks>Each reader has room for 80 events. A slow reader drops the oldest unread events.
    /// The stream ends once the session is disposed, after its final closure notification.</remarks>
    public async IAsyncEnumerable<StreamSessionEvent> WatchLifecycleAsync(
        [EnumeratorCancellation] CancellationToken cancellation = default)
    {
        var channel = Channel.CreateBounded<StreamSessionEvent>(new BoundedChannelOptions(80)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.DropOldest
        });
        lock (gate)
        {
            foreach (var entry in lifecycleHistory)
                channel.Writer.TryWrite(entry);
            if (disposed && previousClosure.IsCompleted)
                channel.Writer.TryComplete();
            else
                lifecycleObservers.Add(channel.Writer);
        }

        try
        {
            await foreach (var entry in channel.Reader.ReadAllAsync(cancellation).ConfigureAwait(false))
                yield return entry;
        }
        finally
        {
            lock (gate)
                lifecycleObservers.Remove(channel.Writer);
        }
    }

    private void CompleteLifecycleObservers()
    {
        foreach (var observer in lifecycleObservers)
            observer.TryComplete();
        lifecycleObservers.Clear();
    }

    /// <summary>Raised as the attempt enters each ready state, including Closing.</summary>
    public event EventHandler<StreamSessionReadyState>? ReadyStateChanged;

    /// <summary>Starts a connection and waits until the transport is ready.</summary>
    public Task ConnectAsync(CancellationToken cancellation = default) =>
        StartConnection(cancellation).Started.Task;

    // Keep the exact attempt even if the peer disconnects immediately after opening.
    internal (IStreamSession Transport, Task Completion, long Number, TrackMeters Meters) ConnectPublisher(CancellationToken cancellation,
        Action<IStreamSession> configure)
    {
        var attempt = StartConnection(cancellation, configure);
        attempt.Started.Task.GetAwaiter().GetResult();
        return (attempt.Publisher!, attempt.TransportCompletion!, attempt.Number, attempt.Tracks!);
    }

    private Attempt StartConnection(CancellationToken cancellation, Action<IStreamSession>? configure = null)
    {
        cancellation.ThrowIfCancellationRequested();
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (current is not null)
                throw new InvalidOperationException("Close the current connection attempt before connecting again.");
            if (pendingCleanup is not null)
                throw new InvalidOperationException("Retry CloseAsync to release the previous WebRTC resource before connecting again.");
            var attempt = new Attempt(++attemptCount);
            current = attempt;
            Task predecessor = previousClosure;
            previousClosure = attempt.Finished.Task;
            _ = Task.Run(() => RunAsync(attempt, predecessor, cancellation, configure));
            return attempt;
        }
    }

    /// <summary>Stops the current attempt. Cancellation limits the wait, while cleanup continues.</summary>
    public Task CloseAsync(CancellationToken cancellation = default) =>
        StopAsync(dispose: false, cancellation);

    public ValueTask DisposeAsync() => new(StopAsync(dispose: true, CancellationToken.None));

    private async Task StopAsync(bool dispose, CancellationToken cancellation)
    {
        Task<Exception?>? closing = null;
        lock (gate)
        {
            if (dispose)
            {
                disposed = true;
                playbackOutputs.Clear();
                Volatile.Write(ref playbackObserver, null);
                mediaStatisticsSource = null;
                if (previousClosure.IsCompleted)
                    CompleteLifecycleObservers();
            }
            if (current is { } attempt)
            {
                attempt.Stop.TrySetResult();
                closing = attempt.Finished.Task;
            }
            else if (!previousClosure.IsCompleted)
            {
                closing = previousClosure;
            }
            else if (pendingCleanup is { } retry)
            {
                closing = cleanupRetry ??= Task.Run(() => RetryCleanupAsync(retry));
            }
        }

        if (closing is not null && await closing.WaitAsync(cancellation).ConfigureAwait(false) is { } error)
            ExceptionDispatchInfo.Throw(error);
    }

    public Task<bool> SendVideoAsync(StreamSample sample, CancellationToken cancellation = default) =>
        SendAsync(sample, video: true, cancellation);

    public Task SendAudioAsync(StreamSample sample, CancellationToken cancellation = default) =>
        SendAsync(sample, video: false, cancellation);

    /// <summary>Returns the tracks accepted for the active WHIP publication, or None otherwise.</summary>
    public WhipMediaTracks GetActiveWhipPublishingTracks()
    {
        lock (gate)
            return state == StreamSessionReadyState.Open &&
                current is { Stop.Task.IsCompleted: false, TransportCompletion.IsCompleted: false,
                    Publisher: INegotiatedPublisher whip }
                ? whip.AcceptedTracks : WhipMediaTracks.None;
    }

    public ScreenFrame? GetVideo() => GetPlayback()?.GetVideo();
    ScreenFrame? IBufferedPlayback.ReadVideo(PlaybackVideoReader reader) =>
        GetPlayback() is { } source ? reader.Read(source) : null;
    object? IBufferedPlayback.ReadVideoIdentity() => StreamPlaybackCursor.VideoIdentity(GetPlayback());

    public ScreenAudioFrame? GetAudio(long firstSample, int samplesPerChannel) =>
        GetPlayback()?.GetAudio(firstSample, samplesPerChannel);

    /// <summary>Samples the active connection's statistics, or returns null when unavailable.</summary>
    /// <param name="resetInterval">Advances the baseline for the next sample on this connection.</param>
    public ConnectionStatistics? GetStatistics(bool resetInterval = false)
    {
        lock (gate)
            return ReadConnectionStatistics(resetInterval, includeUnavailableSrt: false);
    }

    // Called under gate. Read the transport once even when the sample resets its interval.
    private ConnectionStatistics? ReadConnectionStatistics(bool resetInterval, bool includeUnavailableSrt)
    {
        if (state != StreamSessionReadyState.Open || current is not { TransportCompletion.IsCompleted: false } attempt ||
            attempt.Stop.Task.IsCompleted)
            return null;

        var source = attempt.Publisher as IConnectionStatisticsSource
            ?? attempt.Playback as IConnectionStatisticsSource;
        var snapshot = source?.GetStatistics(resetInterval);
        if (snapshot is { IsSrt: true, Srt: null } &&
            (!includeUnavailableSrt || attempt.Publisher is IBoundPublisher { HasConnectedPeer: false }))
            return null;
        return snapshot;
    }

    private IStreamPlayback? GetPlayback()
    {
        lock (gate)
            return state == StreamSessionReadyState.Open ? current?.Playback : null;
    }

    // An encoder may finish after its connection has stopped. Drop that packet only
    // for an attempt-bound output. Direct callers still require an open session.
    internal async Task<bool> SendAsync(StreamSample sample, bool video, CancellationToken cancellation,
        long? expectedAttempt = null)
    {
        Attempt attempt;
        IStreamSession publisher;
        CancellationToken sendCancellation;
        CancellationToken? sharedToken = null;
        lock (gate)
        {
            if (state != StreamSessionReadyState.Open || current?.Publisher is not { } output ||
                current.Stop.Task.IsCompleted)
            {
                if (expectedAttempt.HasValue) return false;
                throw new InvalidOperationException("An open publishing connection is required.");
            }
            if (expectedAttempt.HasValue && (current.Number != expectedAttempt || current.TransportCompletion!.IsCompleted))
                return false;
            if (sample.TrackId != 0 && !format!.HasTrack(video, sample.TrackId))
                throw new ArgumentException("The selected track was not declared for this media kind.", nameof(sample));
            attempt = current;
            publisher = output;
            sendCancellation = attempt.SendStop.Token;
            if (expectedAttempt.HasValue && cancellation == attempt.MixerCancellation)
                sharedToken = attempt.MixerSend?.Token;
        }

        // The mixer uses one token for the live connection. Drain and independent callers
        // still have per-call cancellation and must not cancel subsequent sends.
        using var linked = sharedToken.HasValue ? null :
            CancellationTokenSource.CreateLinkedTokenSource(cancellation, sendCancellation);
        var token = sharedToken ?? linked!.Token;
        try
        {
            await attempt.MediaAccess.WaitAsync(token).ConfigureAwait(false);
            try
            {
                token.ThrowIfCancellationRequested();
                if (!sample.Data.IsEmpty)
                    attempt.Encoded.Add(video, sample.Data.Length);
                // Timed RTMP/SRT return whether output has started. An input can be
                // accepted before the reorder queue produces its first picture.
                bool timed = video && format!.Video.MaxBFrames > 0;
                if (timed && publisher is IMeteredVideoPublisher rtmp)
                    return await rtmp.SendVideoCoreAsync(sample, token, attempt.Tracks![true, sample.TrackId])
                        .ConfigureAwait(false);
                bool accepted = true;
                if (video) accepted = await publisher.SendVideoAsync(sample, token).ConfigureAwait(false);
                else if (publisher is INegotiatedPublisher whip) accepted = whip.TrySendAudio(sample, token);
                else await publisher.SendAudioAsync(sample, token).ConfigureAwait(false);
                if (!sample.Data.IsEmpty)
                {
                    var meter = attempt.Tracks![video, sample.TrackId];
                    if (accepted || (timed && publisher is IMixerPublisher { ReordersVideo: true })) meter.Sent(sample.Data.Length);
                    else meter.Drop();
                }
                return accepted;
            }
            finally { attempt.MediaAccess.Release(); }
        }
        catch (OperationCanceledException) when (expectedAttempt.HasValue &&
            sendCancellation.IsCancellationRequested && !cancellation.IsCancellationRequested)
        {
            return false;
        }
    }

    private async Task RunAsync(Attempt attempt, Task predecessor, CancellationToken cancellation,
        Action<IStreamSession>? configure)
    {
        await predecessor.ConfigureAwait(false);
        state = StreamSessionReadyState.Connecting;
        Exception? failure = null;
        bool started = false;
        Task? automaticLoop = null;
        try
        {
            NotifyHandlers(ReadyStateChanged, StreamSessionReadyState.Connecting);
            Notify(attempt, StreamSessionEventKind.ConnectionAttempt);
            Task completion;
            using (var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
            {
                Task<Task> connecting = Task.Run(() => OpenAsync(attempt, startup.Token, configure));
                Task cancellationRequested = Task.Delay(Timeout.Infinite, startup.Token);
                if (await Task.WhenAny(connecting, attempt.Stop.Task, cancellationRequested).ConfigureAwait(false) != connecting)
                {
                    EnterClosing();
                    try { await startup.CancelAsync().ConfigureAwait(false); }
                    catch (AggregateException error) { failure = error; }
                }
                completion = await connecting.ConfigureAwait(false);
                startup.Token.ThrowIfCancellationRequested();
            }

            lock (gate)
            {
                if (attempt.Stop.Task.IsCompleted)
                    throw new OperationCanceledException();
                if (configure != null && attempt.Publisher is IMixerPublisher)
                {
                    attempt.MixerCancellation = cancellation;
                    attempt.MixerSend = CancellationTokenSource.CreateLinkedTokenSource(cancellation, attempt.SendStop.Token);
                }
                attempt.TransportCompletion = completion;
                attempt.EndpointReady.TrySetResult(null);
                if (format is not null)
                {
                    attempt.Encoded.Read(reset: true);
                    attempt.Tracks = new TrackMeters(format);
                }
                state = StreamSessionReadyState.Open;
                started = true;
            }
            NotifyHandlers(ReadyStateChanged, StreamSessionReadyState.Open);
            Notify(attempt, Mode == StreamSessionMode.Publish ? StreamSessionEventKind.PublishStarted :
                StreamSessionEventKind.PlaybackStarted);
            attempt.Started.TrySetResult();

            Task finished;
            if (automaticPlayback is { } settings)
            {
                automaticLoop = RunPlaybackLoopAsync(attempt, settings.SampleRate, settings.SamplesPerChannel, CancellationToken.None);
                finished = await Task.WhenAny(completion, attempt.Stop.Task, automaticLoop).ConfigureAwait(false);
            }
            else
            {
                finished = await Task.WhenAny(completion, attempt.Stop.Task).ConfigureAwait(false);
            }
            await finished.ConfigureAwait(false);
            if (completion.IsCompleted)
                await completion.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!started && (cancellation.IsCancellationRequested || attempt.Stop.Task.IsCompleted)) { }
        catch (Exception error) { failure ??= error; }

        EnterClosing();
        if (automaticLoop is not null)
        {
            try { await automaticLoop.ConfigureAwait(false); }
            catch (Exception error) { failure ??= error; }
        }
        Exception? closeError = await CloseTransportAsync(attempt, started).ConfigureAwait(false);
        Func<Task>? retry = attempt.Playback is IPendingSession { HasPendingSession: true }
            ? () => attempt.Playback.DisposeAsync().AsTask()
            : attempt.Publisher is IPendingSession { HasPendingSession: true } ? () => ClosePublisherAsync(attempt.Publisher) : null;
        if (retry is not null)
            closeError ??= new IOException("WebRTC session deletion did not complete.");
        failure ??= closeError;
        lock (gate)
        {
            lastPlaybackState = failure != null ? StreamPlaybackState.Failed :
                !started || attempt.Stop.Task.IsCompleted ? StreamPlaybackState.Stopped : StreamPlaybackState.Ended;
            current = null;
            pendingCleanup = retry;
            state = StreamSessionReadyState.Closed;
        }
        NotifyHandlers(ReadyStateChanged, StreamSessionReadyState.Closed);
        Notify(attempt, StreamSessionEventKind.SessionClosed, failure);
        lock (gate)
        {
            if (!started)
            {
                if (failure is not null)
                    attempt.Started.TrySetException(failure);
                else
                    attempt.Started.TrySetCanceled(cancellation);
            }
            attempt.Finished.TrySetResult(closeError);
            if (disposed && current is null && previousClosure.IsCompleted)
                CompleteLifecycleObservers();
        }
    }

    private void EnterClosing()
    {
        lock (gate)
        {
            if (state == StreamSessionReadyState.Closing)
                return;
            state = StreamSessionReadyState.Closing;
            current?.EndpointReady.TrySetResult(null);
        }
        NotifyHandlers(ReadyStateChanged, StreamSessionReadyState.Closing);
    }

    private async Task<Task> OpenAsync(Attempt attempt, CancellationToken cancellation,
        Action<IStreamSession>? configure)
    {
        cancellation.ThrowIfCancellationRequested();
        if (createPublisher is not null)
        {
            var publisher = createPublisher() ?? throw new InvalidOperationException("No publishing transport was supplied.");
            attempt.Publisher = publisher;
            configure?.Invoke(publisher);
            if (publisher is IBoundPublisher srt)
                await srt.PublishAsync(format!, cancellation, endpoint => ReportLocalEndpoint(endpoint, false)).ConfigureAwait(false);
            else
                await publisher.PublishAsync(format!, cancellation).ConfigureAwait(false);
            return publisher.Completion;
        }

        var (playback, completion) = await connectPlayback!(input => attempt.Playback = input,
            () => PlaybackObserver, ReportLocalEndpoint, cancellation).ConfigureAwait(false);
        attempt.Playback = playback;
        return completion;

        void ReportLocalEndpoint(IPEndPoint endpoint, bool listener)
        {
            lock (gate)
            {
                if (current == attempt && !disposed && state == StreamSessionReadyState.Connecting &&
                    !attempt.Stop.Task.IsCompleted && !cancellation.IsCancellationRequested)
                {
                    attempt.ListenerBound = listener;
                    attempt.EndpointReady.TrySetResult(CopyEndpoint(endpoint));
                }
            }
        }
    }

    private static async Task<Exception?> CloseTransportAsync(Attempt attempt, bool started)
    {
        Exception? cancellationError = null;
        try { await attempt.SendStop.CancelAsync().ConfigureAwait(false); }
        catch (AggregateException error) { cancellationError = error; }
        await attempt.MediaAccess.WaitAsync().ConfigureAwait(false);
        try
        {
            if (attempt.Publisher is { } publisher)
            {
                try
                {
                    if (started)
                    {
                        await ClosePublisherAsync(publisher).ConfigureAwait(false);
                    }
                }
                finally { publisher.Dispose(); }
            }
            if (attempt.Playback is { } playback)
                await playback.DisposeAsync().ConfigureAwait(false);
            return cancellationError;
        }
        catch (Exception error)
        {
            return cancellationError is null ? error : new AggregateException(cancellationError, error);
        }
        finally
        {
            attempt.MediaAccess.Release();
            attempt.MixerSend?.Dispose();
            attempt.SendStop.Dispose();
        }
    }

    private static async Task ClosePublisherAsync(IStreamSession publisher)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await publisher.CloseAsync(timeout.Token).ConfigureAwait(false);
    }

    private async Task<Exception?> RetryCleanupAsync(Func<Task> retry)
    {
        Exception? failure = null;
        try { await retry().ConfigureAwait(false); }
        catch (Exception error) { failure ??= error; }
        lock (gate)
        {
            cleanupRetry = null;
            if (failure is null)
                pendingCleanup = null;
        }
        return failure;
    }

    private void Notify(Attempt attempt, StreamSessionEventKind kind, Exception? error = null)
    {
        var notification = new StreamSessionEvent(kind, attempt.Number, state, error);
        lock (gate)
        {
            if (lifecycleHistory.Count == LifecycleHistoryCapacity)
                lifecycleHistory.Dequeue();
            lifecycleHistory.Enqueue(notification);
            foreach (var observer in lifecycleObservers)
                observer.TryWrite(notification);
        }

        NotifyHandlers(LifecycleChanged, notification);
    }

    private void NotifyHandlers<T>(EventHandler<T>? handlers, T notification)
    {
        if (handlers is null)
            return;
        foreach (EventHandler<T> handler in handlers.GetInvocationList())
        {
            try { handler(this, notification); }
            catch (Exception exception) { Trace.TraceWarning("StreamSession handler failed ({0}).", exception.GetType().Name); }
        }
    }

    /// <summary>Samples the current publication. An interval reset is shared with its mixer output.</summary>
    public StreamTrackStatistics[] GetTrackStatistics(bool resetInterval = false)
    {
        TrackMeters? tracks;
        lock (gate) tracks = current?.Tracks;
        return tracks?.Snapshot(resetInterval) ?? [];
    }

    private sealed class Attempt(long number)
    {
        public TrackMeters? Tracks { get; set; }
        public long Number { get; } = number;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool ListenerBound { get; set; }
        public TaskCompletionSource<IPEndPoint?> EndpointReady { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Stop { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<Exception?> Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public SemaphoreSlim MediaAccess { get; } = new(1);
        public CancellationTokenSource SendStop { get; } = new();
        public CancellationToken MixerCancellation { get; set; }
        public CancellationTokenSource? MixerSend { get; set; }
        public int PlaybackLoopRunning;
        public MediaTrafficCounter Encoded { get; } = new();
        public int? EncoderVideoTargetBitrate { get; set; }
        public Task? TransportCompletion { get; set; }
        public IStreamSession? Publisher { get; set; }
        public IStreamPlayback? Playback { get; set; }
    }
}
