using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using HaishinKit.Codecs;
using HaishinKit.Playback;

using HaishinKit.Mixer.Screens;

namespace HaishinKit.Streaming.Srt;

public enum SrtInputState { Stopped, Listening, Connected, Receiving, Reconnecting, Failed, Buffering, Connecting }

public sealed class SrtListener : IStreamPlayback, IBufferedPlayback, IConnectionStatisticsSource, IManagedPlaybackClock, IPlaybackStatus, IPlaybackPolicy
{
    StreamPlaybackState IPlaybackStatus.PlaybackState => State switch
    {
        SrtInputState.Listening => StreamPlaybackState.Listening,
        SrtInputState.Connecting => StreamPlaybackState.Connecting,
        SrtInputState.Connected => StreamPlaybackState.Connected,
        SrtInputState.Buffering => StreamPlaybackState.Buffering,
        SrtInputState.Receiving => StreamPlaybackState.Receiving,
        SrtInputState.Reconnecting => StreamPlaybackState.Reconnecting,
        SrtInputState.Failed => StreamPlaybackState.Failed,
        _ => StreamPlaybackState.Ended
    };

    PlaybackCatchUpPolicy IPlaybackPolicy.CatchUpPolicy => PlaybackCatchUpPolicy.MissingStartupAudio;

    private const int SampleRate = 48000;
    private const int Channels = 2;
    private const int BlockSamples = 1024;
    /// <summary>Video track to decode. Defaults to 0. For untagged TS use the zero-based supported video index in the PMT.</summary>
    public byte VideoTrackId { get; init; }

    /// <summary>Audio track to decode. Defaults to 0. For untagged TS use the zero-based supported audio index in the PMT.</summary>
    public byte AudioTrackId { get; init; }

    /// <summary>Optionally observes decoder and playback output. Set to null to detach.</summary>
    /// <remarks>The registration is retained when this input is stopped and reused.</remarks>
    public IStreamPlaybackObserver? PlaybackObserver
    {
        get => playback.Observer;
        set => playback.Observer = value;
    }

    internal Func<IStreamPlaybackObserver?>? GetPlaybackObserver
    {
        set => playback.GetObserver = value;
    }

    private readonly VideoCodecRegistry videoCodecs;

    public SrtListener() : this(VideoCodecRegistry.Shared) { }

    /// <summary>Uses the specified registry for H.264 and HEVC decoding.</summary>
    public SrtListener(VideoCodecRegistry videoCodecs)
    {
        ArgumentNullException.ThrowIfNull(videoCodecs);
        this.videoCodecs = videoCodecs;
    }

    private readonly DecodedMediaPlayback playback = new(SampleRate, Channels, TimeProvider.System);
    private long legacyAudioSample;
    private CancellationTokenSource? stop;
    private Task? worker;
    private volatile SrtInputState state;
    private volatile SrtSocket? activePeer;
    private volatile IPEndPoint? boundEndpoint;

    public ConnectionStatistics GetStatistics(bool resetInterval = false) =>
        SrtStatistics.Read(activePeer, resetInterval);

    public SrtInputState State => state == SrtInputState.Connected && playback.HasDecodedMedia
        ? playback.IsBuffering ? SrtInputState.Buffering : SrtInputState.Receiving
        : state;
    public bool IsListening => worker is { IsCompleted: false };
    /// <summary>For a native listener using port zero, exposes the bound address once available.</summary>
    /// <remarks>Poll this property while the listener is active; it is null before an ephemeral bind and after it is released.</remarks>
    public IPEndPoint? Endpoint => boundEndpoint;

    public void Start(IPAddress address, int port) => Start(address, port, true);

    public void Start(IPAddress address, int port, SrtListenerOptions options,
        string? passphrase = null, int keyLength = 16) =>
        Start(address, port, options, passphrase, keyLength, null);

    public void Start(IPAddress address, int port, bool useNativeTransport) =>
        Start(address, port, useNativeTransport, null);

    public void Start(IPAddress address, int port, bool useNativeTransport, string? passphrase, int keyLength = 16) =>
        Start(address, port, useNativeTransport, passphrase, keyLength, new SrtListenerOptions());

    public void Start(IPAddress address, int port, bool useNativeTransport, string? passphrase, int keyLength,
        SrtListenerOptions options) => Start(address, port, options, passphrase, keyLength, null);

    internal void Start(IPAddress address, int port, SrtListenerOptions options,
        string? passphrase, int keyLength, Action<IPEndPoint>? bound)
    {
        if (stop is not null)
            throw new InvalidOperationException("Stop the previous SRT listener first.");
        ArgumentNullException.ThrowIfNull(address);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        ArgumentOutOfRangeException.ThrowIfLessThan(port, 0);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, IPEndPoint.MaxPort);
        if (passphrase is not null && (passphrase.Contains('\0') || Encoding.UTF8.GetByteCount(passphrase) is < 10 or > 80))
            throw new ArgumentException("Expected a valid SRT passphrase.", nameof(passphrase));
        if (keyLength is not (16 or 24 or 32))
            throw new ArgumentOutOfRangeException(nameof(keyLength));
        if (address.AddressFamily != AddressFamily.InterNetwork || address.Equals(IPAddress.Any) ||
            address.Equals(IPAddress.Broadcast) || address.GetAddressBytes()[0] >= 224)
            throw new ArgumentException("Select a specific IPv4 unicast address.", nameof(address));
        var endpoint = new IPEndPoint(address, port);
        PlaybackError = null;
        boundEndpoint = port == 0 ? null : endpoint;
        stop = new CancellationTokenSource();
        CancellationToken token = stop.Token;
        state = SrtInputState.Listening;
        worker = Task.Run(() => ListenAsync(endpoint, passphrase, keyLength, options, token, bound));
    }

    public void Play(string url, bool useNativeTransport = true) => Play(url, new SrtCallerOptions(), useNativeTransport);

    public void Play(string url, SrtCallerOptions options, bool useNativeTransport = true) =>
        Play(url, options, useNativeTransport, null);

    internal Task PlaybackWorker => worker!;
    internal Exception? PlaybackError { get; private set; }

    internal void Play(string url, SrtCallerOptions options, bool useNativeTransport, TaskCompletionSource? ready,
        Action<IPEndPoint, bool>? reportLocalEndpoint = null)
    {
        if (stop is not null)
            throw new InvalidOperationException("Stop the previous SRT input first.");
        ArgumentNullException.ThrowIfNull(options);
        var target = SrtDestination.Parse(url, options) ??
            throw new ArgumentException("Expected a supported SRT URL.", nameof(url));
        boundEndpoint = null;
        PlaybackError = null;
        stop = new CancellationTokenSource();
        CancellationToken token = stop.Token;
        state = target.Mode == SrtConnectionMode.Listener ? SrtInputState.Listening : SrtInputState.Connecting;
        worker = Task.Run(() => PlayAsync(target, token, ready, reportLocalEndpoint));
    }

    private async Task PlayAsync(SrtDestination target, CancellationToken cancellation,
        TaskCompletionSource? ready, Action<IPEndPoint, bool>? reportLocalEndpoint)
    {
        try
        {
            using var peer = await target.ConnectAsync(cancellation, endpoint =>
            {
                boundEndpoint = endpoint;
                reportLocalEndpoint?.Invoke(endpoint, true);
            }).ConfigureAwait(false);
            if (target.Mode != SrtConnectionMode.Listener)
                reportLocalEndpoint?.Invoke(peer.LocalEndpoint, false);
            ReceiveNativePeer(peer, cancellation, ready);
            if (!cancellation.IsCancellationRequested)
            {
                if (ready is not null) PlaybackError ??= new IOException($"The SRT {target.Mode} transport ended.");
                state = SrtInputState.Failed;
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            PlaybackError = error;
            Trace.TraceError("SRT {0} input: {1}", target.Mode, error.GetType().Name);
            state = SrtInputState.Failed;
        }
        finally
        {
            boundEndpoint = null;
            playback.Clear();
        }
    }

    private async Task ListenAsync(IPEndPoint endpoint, string? passphrase,
        int keyLength, SrtListenerOptions options, CancellationToken cancellation, Action<IPEndPoint>? bound)
    {
        bool ephemeralPort = endpoint.Port == 0;
        try
        {
            if (cancellation.IsCancellationRequested)
                return;
            // Keep the advertised port reserved across peers for session listeners.
            using var reservedListener = ephemeralPort || bound != null
                ? SrtSocket.Listen(endpoint, passphrase, keyLength, options) : null;
            if (reservedListener is not null)
            {
                boundEndpoint = reservedListener.LocalEndpoint;
                bound?.Invoke(boundEndpoint);
            }

            while (!cancellation.IsCancellationRequested)
            {
                state = SrtInputState.Listening;
                if (reservedListener is not null)
                    ReceiveNative(reservedListener, cancellation);
                else
                {
                    using var listener = SrtSocket.Listen(endpoint, passphrase, keyLength, options);
                    ReceiveNative(listener, cancellation);
                }
                playback.Clear();
                state = SrtInputState.Reconnecting;
                await Task.Delay(300, cancellation).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            PlaybackError = error;
            Trace.TraceError("SRT input: {0}", error.Message);
            state = SrtInputState.Failed;
        }
        finally
        {
            if (ephemeralPort)
                boundEndpoint = null;
            playback.Clear();
        }
    }

    private void ReceiveNative(SrtSocket listener, CancellationToken cancellation)
    {
        using var peer = listener.Accept(cancellation);
        ReceiveNativePeer(peer, cancellation);
    }

    private void ReceiveNativePeer(SrtSocket peer, CancellationToken cancellation, TaskCompletionSource? ready = null)
    {
        playback.NotifyInputStarted();
        activePeer = peer;
        state = SrtInputState.Connected;
        ready?.TrySetResult();
        try
        {
            using var decoder = new SrtPlaybackDecoder(playback, videoCodecs, VideoTrackId, AudioTrackId)
                { Cancellation = cancellation };
            byte[] message = new byte[SrtSocket.PayloadBytes];
            while (!cancellation.IsCancellationRequested)
            {
                int count;
                try { count = peer.Receive(message); }
                catch (IOException error)
                {
                    if (ready is not null) PlaybackError = error;
                    decoder.Finish();
                    return;
                }
                if (count > 0)
                    decoder.Push(message.AsSpan(0, count));
            }
        }
        catch (Exception error) when (error is InvalidDataException or NotSupportedException or COMException)
        {
            if (ready is not null) PlaybackError = error;
            Trace.TraceWarning("SRT peer media rejected: {0}", error.Message);
        }
        finally { activePeer = null; }
    }

    public ScreenFrame? GetVideo() => playback.ReadVideo();
    ScreenFrame? IBufferedPlayback.ReadVideo(PlaybackVideoReader reader) => playback.ReadVideo(reader);
    object? IBufferedPlayback.ReadVideoIdentity() => playback.ReadVideoIdentity();

    ScreenAudioFrame? IManagedPlaybackClock.GetManagedAudio(long firstSample, int samplesPerChannel) =>
        playback.ReadAudio(firstSample, samplesPerChannel, managedClock: true);

    // Standalone Streaming inputs follow forward jumps. A session chooses its own
    // clock for manual reads and uses IManagedPlaybackClock for timed delivery.
    internal bool UseManualAudioClock { get; init; }

    public ScreenAudioFrame? GetAudio(long firstSample, int samplesPerChannel) =>
        playback.ReadAudio(firstSample, samplesPerChannel, managedClock: !UseManualAudioClock);

    public ScreenAudioFrame? GetAudio(int samplesPerChannel) => samplesPerChannel == BlockSamples
        ? playback.ReadAudio(Interlocked.Add(ref legacyAudioSample, BlockSamples) - BlockSamples, BlockSamples) : null;

    public async ValueTask DisposeAsync()
    {
        if (stop is null) return;
        await stop.CancelAsync().ConfigureAwait(false);
        try { if (worker is not null) await worker.ConfigureAwait(false); }
        finally
        {
            stop.Dispose();
            stop = null;
            worker = null;
            boundEndpoint = null;
            state = SrtInputState.Stopped;
        }
    }
}
