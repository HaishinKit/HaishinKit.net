using System.IO;
using System.Net;
using HaishinKit.Containers.MpegTs;

namespace HaishinKit.Streaming.Srt;

public sealed class SrtStreamSession : IStreamSession, IConnectionStatisticsSource, IMixerPublisher, IBoundPublisher
{
    bool IBoundPublisher.HasConnectedPeer => HasConnectedPeer;
    Task IBoundPublisher.PublishAsync(StreamPublishFormat format, CancellationToken cancellation, Action<IPEndPoint>? reportLocalEndpoint) =>
        PublishAsync(format, cancellation, reportLocalEndpoint);

    bool IMixerPublisher.ReordersVideo => true;
    bool IMixerPublisher.SupportsOpusTrim => true;

    void IMixerPublisher.ConfigureMixer(bool useEncoderDecodeTime, Func<byte[]>? h264Probe,
        IReadOnlyDictionary<byte, Func<byte[]>>? renditionProbes) => AcceptMixerDecodeTime = useEncoderDecodeTime;

    public SrtStreamSession(string destination) : this(destination, true) { }

    /// <summary>Creates a native SRT publication. The transport flag is retained for source and binary compatibility.</summary>
    public SrtStreamSession(string destination, bool useNativeTransport)
    {
        this.destination = destination;
    }

    private readonly string destination;
    private readonly SrtCallerOptions? options;
    private readonly object nativeStartupGate = new();
    private NativeStartup? nativeStartup;

    private sealed class NativeStartup(CancellationToken cancellation)
    {
        public CancellationTokenSource Cancellation { get; } = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task? StopTask { get; set; }
    }

    public SrtStreamSession(string destination, SrtCallerOptions options, bool useNativeTransport = true)
        : this(destination, useNativeTransport)
    {
        this.options = options ?? throw new ArgumentNullException(nameof(options));
    }

    public ConnectionStatistics GetStatistics(bool resetInterval = false) =>
        SrtStatistics.Read(Completion.IsCompleted ? null : nativeSocket, resetInterval);

    private SrtSocket? nativeSocket;
    private volatile IPEndPoint? nativeEndpoint;
    private TransportStreamWriter? transportStream;
    private TaskCompletionSource? nativeCompletion;
    private EncodedMediaTimingBuffer? timing;
    // The mixer can supply x265's original DTS. Direct PTS-only callers keep the existing contract.
    internal bool AcceptMixerDecodeTime { get; set; }
    private volatile bool sending;
    private volatile bool closing;

    public Task Completion { get; private set; } = Task.CompletedTask;

    /// <summary>The bound endpoint of a native publication, available before a Listener accepts its peer.</summary>
    /// <remarks>Read this while waiting for a port-zero Listener to bind. The property is null before binding and after close.</remarks>
    public IPEndPoint? LocalEndpoint => nativeEndpoint is { } endpoint ? new(endpoint.Address, endpoint.Port) : null;

    // An idle sender may not observe a peer close through Completion until the next write.
    internal bool HasConnectedPeer
    {
        get
        {
            try { return nativeSocket is { IsConnected: true }; }
            catch (ObjectDisposedException) { return false; }
        }
    }

    internal void CheckNativeConnection()
    {
        if (nativeCompletion is { Task.IsCompleted: false } && nativeSocket is { IsConnected: false })
            nativeCompletion.TrySetException(new IOException("SRT peer disconnected."));
    }

    public static bool TryGetLocalDestination(string text, out string destination)
    {
        destination = "";
        if (!Uri.TryCreate(text.Trim(), UriKind.Absolute, out Uri? uri) ||
            uri.Scheme != "srt" || uri.Host is not ("localhost" or "127.0.0.1") ||
            uri.Port == 0 || uri.UserInfo.Length != 0 ||
            uri.AbsolutePath is not ("" or "/") || uri.Fragment.Length != 0 ||
            uri.Query is not ("" or "?mode=caller"))
            return false;

        int port = uri.Port < 0 ? SrtDestination.DefaultPort : uri.Port;
        destination = $"srt://127.0.0.1:{port}?mode=caller&transtype=live&connect_timeout=2000&pkt_size=1316";
        return true;
    }

    public static bool TryGetDestination(string text, out string destination)
    {
        if (TryGetLocalDestination(text, out destination))
            return true;
        var target = SrtDestination.Parse(text);
        destination = target?.ToUrl() ?? "";
        return target is not null;
    }

    public Task PublishAsync(StreamPublishFormat format, CancellationToken cancellation) =>
        PublishAsync(format, cancellation, null);

    internal async Task PublishAsync(StreamPublishFormat format, CancellationToken cancellation,
        Action<IPEndPoint>? reportLocalEndpoint)
    {
        cancellation.ThrowIfCancellationRequested();
        await PublishNativeAsync(format, cancellation, reportLocalEndpoint).ConfigureAwait(false);
    }

    private TransportStreamWriter PrepareFormat(StreamPublishFormat format)
    {
        // Validate and snapshot all tracks before opening a socket.
        var writer = new TransportStreamWriter(data => nativeSocket!.Send(data), token => nativeSocket!.Flush(token), format);
        ArgumentOutOfRangeException.ThrowIfNegative(format.Video.MaxBFrames);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(format.Video.MaxBFrames, 16);
        timing = format.Video.MaxBFrames == 0 ? null :
            new EncodedMediaTimingBuffer(format.Video.MaxBFrames, format.Video.FrameRate,
                allowAudioPreroll: format.Audio.Codec == AudioStreamCodec.Opus, acceptDecodeTime: AcceptMixerDecodeTime);
        return writer;
    }

    private async Task PublishNativeAsync(StreamPublishFormat format, CancellationToken cancellation,
        Action<IPEndPoint>? reportLocalEndpoint)
    {
        NativeStartup startup;
        lock (nativeStartupGate)
        {
            if (closing || nativeStartup is not null || nativeSocket is not null)
                throw new InvalidOperationException("Create a new SRT session for each publication.");
            startup = new(cancellation);
            nativeStartup = startup;
        }

        SrtSocket? socket = null;
        try
        {
            var writer = PrepareFormat(format);
            var target = SrtDestination.Parse(destination, options) ??
                throw new NotSupportedException("Expected a supported SRT URL.");
            var token = startup.Cancellation.Token;
            socket = await target.ConnectAsync(token, endpoint =>
            {
                nativeEndpoint = endpoint;
                reportLocalEndpoint?.Invoke(endpoint);
            }).ConfigureAwait(false);
            var connectedEndpoint = socket.LocalEndpoint;
            lock (nativeStartupGate)
            {
                if (closing)
                    throw new OperationCanceledException("The SRT session closed during startup.", token);
                token.ThrowIfCancellationRequested();
                nativeSocket = socket;
                nativeEndpoint = connectedEndpoint;
                transportStream = writer;
                nativeCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
                Completion = nativeCompletion.Task;
                socket = null;
            }
            if (target.Mode != SrtConnectionMode.Listener)
                reportLocalEndpoint?.Invoke(connectedEndpoint);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            cancellation.ThrowIfCancellationRequested();
            throw;
        }
        finally
        {
            try
            {
                socket?.Dispose();
                Task? stopTask;
                lock (nativeStartupGate)
                {
                    if (nativeSocket is null)
                        nativeEndpoint = null;
                    nativeStartup = null;
                    stopTask = startup.StopTask;
                }
                if (stopTask is not null)
                    await stopTask.ConfigureAwait(false);
            }
            finally
            {
                startup.Cancellation.Dispose();
                startup.Finished.TrySetResult();
            }
        }
    }

    private Task StopStartup()
    {
        lock (nativeStartupGate)
        {
            closing = true;
            if (nativeSocket is not null || nativeStartup is not { } startup)
                return Task.CompletedTask;

            // Mark cancellation under the same gate that installs the connected socket.
            // Run its callbacks outside the gate and wait for the startup to release any socket.
            startup.StopTask ??= startup.Cancellation.CancelAsync();
            return startup.Finished.Task;
        }
    }

    public Task<bool> SendVideoAsync(StreamSample sample, CancellationToken cancellation)
    {
        try
        {
            if (timing is { } buffer)
            {
                if (sample.TrackId != 0)
                    throw new ArgumentException("SRT B-frame timing only supports track 0.", nameof(sample));
                // SRT writes are synchronous. Hold the borrowed batch until all TS packets are copied.
                lock (buffer)
                {
                    cancellation.ThrowIfCancellationRequested();
                    WriteTimed(buffer.Append(sample, isVideo: true), cancellation);
                }
            }
            else WriteVideo(sample, cancellation);
            return Task.FromResult(sending);
        }
        catch (OperationCanceledException error) when (error.CancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<bool>(error.CancellationToken);
        }
        catch (Exception error)
        {
            return Task.FromException<bool>(error);
        }
    }

    private void WriteVideo(StreamSample sample, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var writer = transportStream ?? throw new InvalidOperationException("SRT is not publishing.");
        try { sending = writer.WriteVideo(sample, closing ? cancellation : CancellationToken.None); }
        catch (IOException error)
        {
            nativeCompletion!.TrySetException(error);
            throw;
        }
    }

    public Task SendAudioAsync(StreamSample sample, CancellationToken cancellation)
    {
        if (timing is not { } buffer)
        {
            WriteAudio(sample, cancellation);
            return Task.CompletedTask;
        }

        if (sample.TrackId != 0)
            throw new ArgumentException("SRT B-frame timing only supports track 0.", nameof(sample));
        lock (buffer)
        {
            if (cancellation.IsCancellationRequested) return Task.FromCanceled(cancellation);
            var samples = buffer.Append(sample, isVideo: false);
            try
            {
                WriteTimed(samples, cancellation);
                return Task.CompletedTask;
            }
            catch (OperationCanceledException error) when (error.CancellationToken.IsCancellationRequested)
            {
                return Task.FromCanceled(error.CancellationToken);
            }
            catch (Exception error)
            {
                return Task.FromException(error);
            }
        }
    }

    private void WriteAudio(StreamSample sample, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var writer = transportStream ?? throw new InvalidOperationException("SRT is not publishing.");
        try { writer.WriteAudio(sample, closing ? cancellation : CancellationToken.None); }
        catch (IOException error)
        {
            nativeCompletion!.TrySetException(error);
            throw;
        }
    }

    private void WriteTimed(List<EncodedMediaTimingBuffer.TimedSample> samples, CancellationToken cancellation)
    {
        foreach (var item in samples)
        {
            if (item.Video)
                WriteVideo(item.Sample, cancellation);
            else
                WriteAudio(item.Sample, cancellation);
        }
    }
    public async Task CloseAsync(CancellationToken cancellation)
    {
        await StopStartup().WaitAsync(cancellation).ConfigureAwait(false);
        if (nativeSocket is not null && transportStream is { } writer)
        {
            using var close = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            close.CancelAfter(TimeSpan.FromSeconds(2));
            try
            {
                await Task.Run(() =>
                {
                    if (timing is { } buffer)
                        lock (buffer) WriteTimed(buffer.Complete(), close.Token);
                    close.Token.ThrowIfCancellationRequested();
                    writer.Flush(close.Token);
                }, close.Token).ConfigureAwait(false);
                nativeCompletion!.TrySetResult();
            }
            catch (OperationCanceledException error) when (cancellation.IsCancellationRequested)
            {
                nativeCompletion!.TrySetCanceled(cancellation);
                throw new OperationCanceledException(error.Message, error, cancellation);
            }
            catch (OperationCanceledException error) when (close.IsCancellationRequested)
            {
                var timeout = new IOException("SRT exceeded the graceful close budget.", error);
                nativeCompletion!.TrySetException(timeout);
                throw timeout;
            }
            catch (Exception error)
            {
                nativeCompletion!.TrySetException(error);
                throw;
            }
            finally
            {
                nativeSocket.Dispose();
                nativeSocket = null;
                nativeEndpoint = null;
                transportStream = null;
                timing = null;
            }
            return;
        }
        await Completion.WaitAsync(cancellation).ConfigureAwait(false);
    }

    public void Dispose()
    {
        StopStartup().GetAwaiter().GetResult();
        nativeSocket?.Dispose();
        nativeEndpoint = null;
        transportStream = null;
        timing = null;
        nativeCompletion?.TrySetResult();
    }
}
