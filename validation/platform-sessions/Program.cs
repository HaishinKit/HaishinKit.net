using System.Net;
using HaishinKit.Codecs;
using HaishinKit.Mixer;
using HaishinKit.Mixer.Audio;
using HaishinKit.Mixer.Screens;
using HaishinKit.Playback;
using HaishinKit.Streaming;
using HaishinKit.Streaming.Rtmp;
using HaishinKit.Streaming.Srt;
using HaishinKit.Streaming.WebRtc;

static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

// The session factory, registry and transports must share a single public set of contracts.
var sdk = typeof(StreamSession).Assembly;
var transports = new[] { typeof(RtmpStreamSession).Assembly, typeof(SrtStreamSession).Assembly, typeof(WhipStreamSession).Assembly };
Require(transports.Distinct().Count() == 3 && !transports.Contains(sdk), "Expected separate streaming assemblies.");
Require(!sdk.GetReferencedAssemblies().Any(a => a.Name!.StartsWith("HaishinKit.Streaming", StringComparison.Ordinal)),
    "The base package references an optional protocol.");
foreach (var transport in transports)
    Require(!transport.GetReferencedAssemblies().Any(a => a.Name!.StartsWith("HaishinKit.Streaming", StringComparison.Ordinal)),
        $"Unexpected protocol dependency in {transport.GetName().Name}.");
var exported = transports.Append(sdk).Append(typeof(StreamingProtocols).Assembly)
    .SelectMany(assembly => assembly.GetExportedTypes()).ToArray();
foreach (var contract in new[] { typeof(StreamSession), typeof(StreamSessionFactory), typeof(StreamSessionRegistry),
    typeof(IStreamSession), typeof(IStreamPlayback), typeof(IStreamPlaybackObserver), typeof(IStreamPlaybackOutput),
    typeof(IConnectionStatisticsSource), typeof(RtmpInput), typeof(SrtListener), typeof(WhepPlayback),
    typeof(RtmpStreamSession), typeof(SrtStreamSession), typeof(WhipStreamSession) })
    Require(exported.Count(t => t.FullName == contract.FullName) == 1, $"Expected one public {contract.Name}.");

foreach (var provider in new[] { typeof(HaishinKit.Codecs.Opus.OpusEncoder), typeof(HaishinKit.Codecs.Vpx.Vp9Encoder) })
    Require(provider.IsPublic && provider.Assembly != typeof(StreamSession).Assembly &&
        !exported.Contains(provider), $"Expected optional assembly for {provider.Name}.");

Require(!exported.Any(t => t.Name == "LinuxHardwareVideoDecoderFactory"), "Use the shared NVDEC factory.");

// Legacy untyped defaults must continue to bind to the original options overloads.
{
    const string endpoint = "rtmp://127.0.0.1/live/test";
    await using var normal = StreamSessionFactory.CreatePlaybackSession(endpoint, default);
    await using var managedDefault = StreamSessionFactory.CreateManagedPlaybackSession(endpoint, default);
    await using var rtmpDefault = StreamSessionFactory.CreateRtmpListenerSession(0, default);
    await using var srtDefault = StreamSessionFactory.CreateSrtListenerSession(IPAddress.Loopback, 0, new());
    await using var selected = StreamSessionFactory.CreateManagedPlaybackSession(endpoint, new StreamTrackSelection(1, 2));
}
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
var token = timeout.Token;
var format = new StreamPublishFormat(new(VideoStreamCodec.H264AnnexB, 160, 96, 30, default),
    new(AudioStreamCodec.Opus, 48000, 2, default)) { VideoBitrate = 900000, AudioBitrate = 64000 };
foreach (string url in new[] { "rtmp://127.0.0.1/live/test", "srt://127.0.0.1:9000", "https://example.invalid/session" })
{
    await using var tx = StreamSessionFactory.CreatePublishingSession(url, format);
    await using var rx = StreamSessionFactory.CreatePlaybackSession(url);
    await using var managed = StreamSessionFactory.CreateManagedPlaybackSession(url, videoCodecs: new VideoCodecRegistry());
    using var screen = new MediaOutputScreenObject(rx);
    Require(tx.Mode == StreamSessionMode.Publish && rx.Mode == StreamSessionMode.Playback &&
        managed.Mode == StreamSessionMode.Playback && !tx.IsConnected && !managed.IsConnected &&
        screen.GetFrame(0) == null, "Factories must not connect on construction.");
}

try
{
    await using var invalid = StreamSessionFactory.CreatePlaybackSession(
        "srt://127.0.0.1:9000", useVulkanAv1Decoder: true);
    throw new InvalidOperationException("SRT silently ignored the explicit RTMP Vulkan decoder.");
}
catch (ArgumentException error) when (error.ParamName == "useVulkanAv1Decoder") { }

var registry = new StreamSessionRegistry();
int opened = 0, disposed = 0;
registry.RegisterPlayback("fixture", (_, _) =>
{
    IStreamPlayback source = new Source((byte)++opened, () => disposed++);
    return Task.FromResult((source, Task.Delay(Timeout.Infinite, token)));
});
await using (var rx = registry.CreatePlaybackSession("fixture://host/play"))
using (var screen = new MediaOutputScreenObject())
{
    rx.RegisterPlaybackOutput(screen);
    for (byte n = 1; n <= 2; n++)
    {
        rx.SetAutomaticPlayback(n == 2);
        await rx.ConnectAsync(token);
        if (n == 1) Require(rx.DeliverPlayback(0, 960), "Manual playback failed.");
        else while (screen.GetFrame(0)?.Pixels.Span[0] != n) await Task.Delay(10, token);
        Require(rx.IsConnected && screen.GetFrame(0)?.Pixels.Span[0] == n,
            "Decoded video did not reach the screen.");
        await rx.CloseAsync(token);
        Require(disposed == n && !rx.IsConnected, "Playback source was not released.");
    }
    Require(rx.GetLifecycleHistory().Count(e => e.Kind == StreamSessionEventKind.PlaybackStarted) == 2,
        "Playback attempts were not recorded.");
}

// Custom handlers must be able to round-trip a hostless listener URL through System.Uri.
var customSrt = new StreamSessionRegistry();
static void CheckListener(Uri endpoint)
{
    Require(SrtStreamSession.TryGetDestination(endpoint.AbsoluteUri, out string parsed) &&
        parsed.Contains("mode=listener") && (endpoint.Port == 0 || parsed.Contains("latency=200000")),
        "A hostless SRT listener lost its mode or latency.");
}
customSrt.RegisterPublisher("srt", endpoint => { CheckListener(endpoint); return new Publisher(); });
customSrt.RegisterPlayback("srt", (endpoint, _) =>
{
    CheckListener(endpoint);
    return Task.FromResult(((IStreamPlayback)new Source(1, () => { }), Task.Delay(Timeout.Infinite, token)));
});
foreach (var url in new[] { "srt://:0", "srt://:9000?latency=200000", "srt://:9000?latency=200000&mode=listener" })
{
    using var sender = customSrt.CreatePublisher(url);
    await using var receiver = customSrt.CreatePlaybackSession(url);
    await receiver.ConnectAsync(token);
}

// A session binds a factory at creation and creates fresh transports from it on reconnect.
int originalCalls = 0, replacementCalls = 0;
StreamSessionRegistry.Default.RegisterPublisher("rebind", _ => { originalCalls++; return new Publisher(); });
await using (var existing = StreamSessionFactory.CreatePublishingSession("rebind://host/live", format))
{
    await existing.ConnectAsync(token);
    await existing.CloseAsync(token);
    StreamSessionRegistry.Default.RegisterPublisher("rebind", _ => { replacementCalls++; return new Publisher(); });
    await existing.ConnectAsync(token);
    await using var next = StreamSessionFactory.CreatePublishingSession("rebind://host/live", format);
    await next.ConnectAsync(token);
    Require(originalCalls == 2 && replacementCalls == 1, "Reconnect switched the selected publisher factory.");
}

await TestPendingVulkanProbe(token);
await TestSrtCounterGap(format, token);
if (args.Contains("--srt"))
{
    await TestSrtListener(token);
    await TestIdleSrtDisconnect(token);
}

var folder = Directory.CreateTempSubdirectory("hk-sessions-");
try
{
    registry.RegisterPublisher("fixture", _ => new Publisher());
    await using (var concurrent = registry.CreatePublishingSession("fixture://host/counters", format))
    {
        await concurrent.ConnectAsync(token);
        var packet = new StreamSample(new byte[5], default);
        var sending = Task.Run(async () =>
        {
            for (int i = 0; i < 10000; i++) await concurrent.SendVideoAsync(packet, token);
        }, token);
        do
        {
            var track = concurrent.GetTrackStatistics(resetInterval: true)[0];
            Require(track.Bytes == track.Units * 5 &&
                Math.Abs(track.BitsPerSecond - track.UnitsPerSecond * 40) < Math.Max(1, track.BitsPerSecond) * 1e-10,
                "Track counts were split across sampling intervals.");
            Thread.Yield();
        } while (!sending.IsCompleted);
        await sending;
        Require(concurrent.GetTrackStatistics()[0].Units == 10000, "Concurrent sampling lost packets.");
    }
    await using var tx = registry.CreatePublishingSession("fixture://host/live", format);
    var archive = KotlinCompatibilityProfile.CreateDiagnosticArchive(folder.FullName);
    using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
    var progress = new SampleProgress();
    var recording = archive.RecordWithProgressAsync(tx, progress, TimeSpan.FromMilliseconds(100), cancellation: stop.Token);
    await tx.ConnectAsync(token);
    Require(await tx.SendVideoAsync(new(new byte[5], TimeSpan.Zero), token), "Video submission failed.");
    await tx.SendAudioAsync(new(new byte[3], TimeSpan.Zero), token);
    Require(tx.GetStatisticsSnapshot()?.Media?.Encoding?.Total is { VideoBytes: 5, AudioBytes: 3 },
        "Encoded traffic was not counted.");
    await Task.WhenAny(progress.Ready.Task, recording).WaitAsync(token);
    await tx.CloseAsync(token);
    stop.Cancel();
    var id = await recording.WaitAsync(token);
    Require(archive.List().Single().Id == id && (await archive.LatestSampleAsync(id, token))?.Media?.Encoding?.Total.VideoBytes == 5,
        "Archive did not retain the statistics sample.");
    if (args.Contains("--sqlite"))
    {
        var path = Path.Combine(folder.FullName, "kotlin.sqlite");
        await archive.ExportSqliteAsync(id, Path.Combine(folder.FullName, "session.sqlite"), token);
        await archive.ExportKotlinSqliteAsync(id, path, new("RTMP", "H264", "Opus", format.VideoBitrate), token);
        Require(KotlinSqliteRecording.Open(path).GetSummary().SampleCount > 0, "SQLite sample lost.");
        await LiveSqliteValidation.RunAsync(folder.FullName, token);
    }
}
finally { folder.Delete(recursive: true); }

var codecs = new VideoCodecRegistry();
var tracker = new TrackingDecoder();
codecs.Register(tracker);
await using var input = new RtmpInput(codecs);
if (OperatingSystem.IsMacOS())
{
    Require(!input.ProbeVulkanAv1Decoder(), "Unexpected Vulkan AV1 decoder.");
#if !WINDOWS
    Require(input.ProbeHlgAv1Decoder() == (HaishinKit.Codecs.VideoToolbox.VideoToolboxAv1Decoder.IsHardwareSupported ||
        HaishinKit.Codecs.Aom.AomHlgDecoder.Available), "Unexpected macOS AV1 HLG support.");
#endif
}
if (OperatingSystem.IsMacOS() || args.Contains("--native"))
{
    await using var vulkan = new RtmpInput { HlgPlayback = true, UseVulkanAv1Decoder = true };
    Require(vulkan.ProbeHlgAv1Decoder() == vulkan.ProbeVulkanAv1Decoder() && !vulkan.IsRunning,
        "AV1 HLG must respect the explicit Vulkan selection without starting playback.");
}
if (args.Contains("--native"))
{
    PlaybackDecoderProbe.Initialize(VideoStreamCodec.H264AnnexB);
    PlaybackDecoderProbe.Initialize(AudioStreamCodec.Opus);
    PlaybackDecoderProbe.Initialize(AudioStreamCodec.AacRaw);

    await TestRtmpBindFailure(token);
    await TestMixerLoopback(token);
    await using var receiver = StreamSessionFactory.CreateRtmpListenerSession(0, codecs);
    int port = await BindListener(receiver, token);
    var vp8 = new StreamPublishFormat(new(VideoStreamCodec.Vp8, 160, 96, 30, default),
        new(AudioStreamCodec.AacRaw, 48000, 2, new byte[] { 0x11, 0x90 }));
    await using var tx = StreamSessionFactory.CreatePublishingSession($"rtmp://127.0.0.1:{port}/live/test", vp8);
    await tx.ConnectAsync(token);
    // Reuse the VP8 picture from validation/linux-video/VpxRtmpValidation.cs.
    var key = Convert.FromBase64String("UAUAnQEqnwBfAABHCIWFiJmEiAICAAYoDwh1VJruIdVSa7iHVUmu4h1VJruIdVSa7iG8AP7+pTYA");
    await tx.SendVideoAsync(new(key, TimeSpan.Zero) { IsKeyFrame = true }, token);
    var received = await tracker.Picture.Task.WaitAsync(token);
    Require(received.SequenceEqual(key), "Registered VP8 decoder did not receive the picture.");
    Require(receiver.GetStatistics()?.Total.VideoBytes > 0, "RTMP peer statistics were not recorded.");
    await tx.CloseAsync(token);
    while (receiver.PlaybackState != StreamPlaybackState.Listening) await Task.Delay(10, token);
    Require(receiver.IsConnected && receiver.LocalEndpoint?.Port == port, "RTMP listener lost its port after disconnect.");
    Require(receiver.GetStatistics()?.Total == default(MediaTraffic) &&
        receiver.GetStatisticsSnapshot()?.Connection is { Total.VideoBytes: 0, TransportBytesReceived: null },
        "Idle RTMP listener retained its previous peer's counters.");
    Console.WriteLine("PASS: native H.264, AAC, Opus probes and Enhanced RTMP session with per-input VP8 decoder");
}
Console.WriteLine("PASS: session factories, playback reconnect, screen delivery, publishing, statistics and archive");

static async Task TestPendingVulkanProbe(CancellationToken token)
{
    // Stand in for a stalled native driver on hosts without Vulkan Video.
    const System.Reflection.BindingFlags hidden = System.Reflection.BindingFlags.NonPublic;
    var field = typeof(RtmpInput).GetField("pendingVulkanProbe", hidden | System.Reflection.BindingFlags.Static)!;
    var method = typeof(RtmpInput).GetMethod("PrepareVulkanAv1Async", hidden | System.Reflection.BindingFlags.Instance)!;
    var stalled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    field.SetValue(null, stalled.Task);
    try
    {
        await using var input = new RtmpInput(useVulkanAv1Decoder: true);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task pending = (Task)method.Invoke(input, [cancel.Token])!;
        cancel.Cancel();
        try
        {
            await pending.WaitAsync(token);
            throw new InvalidOperationException("Vulkan probe ignored cancellation.");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        Task retry = (Task)method.Invoke(input, [token])!;
        Require(!retry.IsCompleted && field.GetValue(null) == stalled.Task, "Retry started a second driver probe.");
        stalled.SetResult(true);
        await retry.WaitAsync(token);
        Require(input.ProbeVulkanAv1Decoder(), "Session startup lost its successful probe.");
    }
    finally
    {
        stalled.TrySetResult(false);
        field.SetValue(null, null);
    }
}

static async Task TestIdleSrtDisconnect(CancellationToken token)
{
    using var listener = SrtSocket.Listen(new IPEndPoint(IPAddress.Loopback, 0));
    var format = new StreamPublishFormat(new(VideoStreamCodec.H264AnnexB, 160, 96, 30, default),
        new(AudioStreamCodec.AacRaw, 48000, 2, new byte[] { 0x11, 0x90 }));
    await using var tx = StreamSessionFactory.CreatePublishingSession($"srt://127.0.0.1:{listener.LocalEndpoint.Port}", format);
    var accepted = Task.Run(() => listener.Accept(token), token);
    await tx.ConnectAsync(token);
    using (var peer = await accepted.WaitAsync(token))
    {
        Require(tx.GetStatisticsSnapshot(false, includeUnavailableSrt: true) is { Connection.IsSrt: true },
            "Connected SRT publisher has no snapshot.");
    }
    // No send call should be needed to distinguish a closed peer from a missing counter.
    for (int i = 0; i < 60 && tx.GetStatisticsSnapshot(false, includeUnavailableSrt: true) != null; i++)
        await Task.Delay(50, token);
    bool ended = tx.GetStatisticsSnapshot(false, includeUnavailableSrt: true) == null;
    // The peer is already gone. A graceful close can no longer flush the native send buffer.
    try { await tx.CloseAsync(token); }
    catch (IOException) { }
    Require(ended, "An idle SRT publisher reported a closed peer as a statistics gap.");
    Console.WriteLine("PASS: idle SRT peer disconnect ends snapshots");
}

static async Task TestSrtCounterGap(StreamPublishFormat format, CancellationToken token)
{
    int resets = 0;
    bool pause = false;
    using var resume = new ManualResetEventSlim();
    var sampling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var registry = new StreamSessionRegistry();
    var sample = new ConnectionStatistics(default, default, TimeSpan.Zero) { IsSrt = true };
    registry.RegisterPublisher("fixture", _ => new Publisher(reset =>
    {
        if (reset) resets++;
        return sample;
    }));
    await using var tx = registry.CreatePublishingSession("fixture://host/srt", format);
    tx.SetMediaStatisticsSource(_ =>
    {
        if (pause)
        {
            sampling.TrySetResult();
            resume.Wait(token);
        }
        return null;
    });
    await tx.ConnectAsync(token);
    await tx.SendVideoAsync(new(new byte[5], TimeSpan.Zero), token);
    Require(tx.GetStatistics() == null && tx.GetStatisticsSnapshot() == null, "Missing counters must stay opt-in.");
    var gap = tx.GetStatisticsSnapshot(resetInterval: true, includeUnavailableSrt: true);
    Require(resets == 1 && gap is { Attempt: 1, Connection: { IsSrt: true, Srt: null }, Media.Encoding.Interval.VideoBytes: 5 },
        "Missing SRT counters lost the active attempt, media counters or interval baseline.");
    sample = sample with { Srt = new(null, default, default, default, default, 1.25, 0, 0, default, default, default) };
    await tx.SendVideoAsync(new(new byte[3], TimeSpan.FromSeconds(1)), token);
    Require(tx.GetStatisticsSnapshot() is { Attempt: 1, Connection.Srt.SendMegabitsPerSecond: 1.25,
        Media.Encoding: { Interval.VideoBytes: 3, Total.VideoBytes: 8 } }, "Statistics did not recover on the same attempt.");

    // Force a reconnect while the previous attempt's media callback is outside the lifecycle lock.
    sample = sample with { Srt = null };
    pause = true;
    var pending = Task.Run(() => tx.GetStatisticsSnapshot(resetInterval: false, includeUnavailableSrt: true), token);
    try
    {
        await sampling.Task.WaitAsync(token);
        await tx.CloseAsync(token);
        await tx.ConnectAsync(token);
    }
    finally { resume.Set(); }
    Require(await pending.WaitAsync(token) == null, "A superseded attempt published a stale snapshot.");
    Require(tx.GetStatisticsSnapshot(false, true) is { Attempt: 2, Media.Encoding.Total.VideoBytes: 0 },
        "Reconnected session inherited encoded counters.");
    await tx.CloseAsync(token);
    Require(tx.GetStatisticsSnapshot(false, true) == null, "A closed session reported a counter gap.");
    Console.WriteLine("PASS: SRT counter gaps, recovery and reconnect");
}

static async Task<int> BindListener(StreamSession listener, CancellationToken token)
{
    Require(listener.Mode == StreamSessionMode.Playback && !listener.IsConnected && listener.LocalEndpoint == null,
        "An inactive listener still owns an endpoint.");
    await listener.ConnectAsync(token);
    var bound = await listener.WaitForLocalEndpointAsync(token);
    Require(listener.IsConnected && listener.PlaybackState == StreamPlaybackState.Listening &&
        bound is { Port: > 0 } && bound.Address.Equals(IPAddress.Loopback) && bound.Equals(listener.LocalEndpoint),
        "Explicit listener should open on bind, before a peer connects.");
    return bound!.Port;
}

static async Task TestRtmpBindFailure(CancellationToken token)
{
    using var occupied = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
    occupied.Start();
    int port = ((IPEndPoint)occupied.LocalEndpoint).Port;
    await using var listener = StreamSessionFactory.CreateRtmpListenerSession(port);
    try
    {
        await listener.ConnectAsync(token);
        throw new InvalidOperationException("Listener opened on a port that is in use.");
    }
    catch (System.Net.Sockets.SocketException) { }
    Require(listener.PlaybackState == StreamPlaybackState.Failed && listener.LocalEndpoint == null,
        "Failed bind reported a live port.");
    occupied.Stop();
    Require(await BindListener(listener, token) == port, "A failed bind prevented reconnect.");
    await listener.CloseAsync(token);
    Require(listener.PlaybackState == StreamPlaybackState.Stopped && listener.LocalEndpoint == null,
        "Closed RTMP listener kept its endpoint.");
    Console.WriteLine("PASS: RTMP bind failure, recovery and close");
}

static async Task TestSrtListener(CancellationToken token)
{
    Task<SrtSocket> Connect(IPEndPoint endpoint) =>
        Task.Run(() => SrtSocket.Connect(endpoint, null, 16, new SrtCallerOptions(), token), token);

    await using var listener = StreamSessionFactory.CreateSrtListenerSession(IPAddress.Loopback, 0);
    int port = await BindListener(listener, token);
    for (int i = 0; i < 2; i++)
    {
        using (await Connect(new IPEndPoint(IPAddress.Loopback, port)))
        {
            while (listener.PlaybackState != StreamPlaybackState.Connected) await Task.Delay(10, token);
        }
        while (listener.PlaybackState != StreamPlaybackState.Listening) await Task.Delay(10, token);
        Require(listener.IsConnected && listener.LocalEndpoint?.Port == port, "SRT listener lost its port after disconnect.");
    }
    await listener.CloseAsync(token);
    await BindListener(listener, token);
    await listener.CloseAsync(token);

    // The URL-based listener still waits for a peer after reporting its bound endpoint.
    await using var input = StreamSessionFactory.CreatePlaybackSession("srt://127.0.0.1:0?mode=listener");
    var opening = input.ConnectAsync(token);
    var endpoint = await input.WaitForLocalEndpointAsync(token);
    Require(endpoint is { Port: > 0 } && !opening.IsCompleted && !input.IsConnected &&
        input.PlaybackState == StreamPlaybackState.Listening,
        "URL-based SRT listener completed before accepting a peer.");
    using var peer = await Connect(endpoint!);
    await opening.WaitAsync(token);
    Require(input.IsConnected, "SRT listener missed the incoming peer.");
    await input.CloseAsync(token);
    using var server = SrtSocket.Listen(new IPEndPoint(IPAddress.Loopback, 0));
    await using var caller = StreamSessionFactory.CreatePlaybackSession($"srt://127.0.0.1:{server.LocalEndpoint.Port}");
    var observer = new StartObserver(caller);
    caller.PlaybackObserver = observer;
    var accepted = Task.Run(() => server.Accept(token), token);
    await caller.ConnectAsync(token);
    using var connection = await accepted.WaitAsync(token);
    Require(observer.State == StreamPlaybackState.Connecting && caller.LocalEndpoint is { Port: > 0 },
        "SRT caller should not appear to be listening when it reports its local endpoint.");
    await caller.CloseAsync(token);
    Console.WriteLine("PASS: explicit SRT listener, peer replacement, rebind, URL-based accept and caller state");
}

static async Task TestMixerLoopback(CancellationToken token)
{
    await using var receiver = StreamSessionFactory.CreateRtmpListenerSession(0);
    int port = await BindListener(receiver, token);

    // All encoder calls, including disposal, stay on this worker thread.
    await Task.Run(() =>
    {
        var mixer = new MediaMixer(160, 96, null, new MixerAudioFormat(48000, 2));
        var pixels = new byte[mixer.VideoFrameBytes];
        var tone = new short[3200];
        for (int i = 0; i < tone.Length; i++)
            tone[i] = (short)(8000 * Math.Sin(2 * Math.PI * 440 * (i / 2) / 48000));
        var mixed = new short[tone.Length];
        using var output = MediaMixerOutput.StartPublishing(mixer, $"rtmp://127.0.0.1:{port}/live/mixer",
            new MediaMixerEncoding(VideoBitrate: 300000), token);
        Require(output.Session.IsConnected, "Mixer publisher did not connect.");
        long read = 0;
        bool picture = false, sound = false;
        for (int i = 0; i < 90 && !(picture && sound); i++)
        {
            var pts = TimeSpan.FromTicks(i * TimeSpan.TicksPerSecond / 30);
            mixer.MixVideo([], pixels, pts);
            mixer.MixAudio([new AudioTrack(tone, 2)], mixed, pts);
            if (token.WaitHandle.WaitOne(33)) token.ThrowIfCancellationRequested();
            picture |= receiver.GetVideo() is { Width: 160, Height: 96 };
            if (receiver.GetAudio(read, 1600) is { Channels: 2 } audio)
            {
                sound |= audio.Samples.Span.ContainsAnyExcept((short)0);
                read += 1600;
            }
        }
        Require(picture && sound, "Missing H.264 picture or Opus sound from the mixer.");
        Require(output.Session.GetStatisticsSnapshot()?.Media?.Encoding is { Total.VideoUnits: > 0, Total.AudioUnits: > 0 },
            "Mixer encoded traffic missing from the session snapshot.");
    }, token);
    Console.WriteLine("PASS: MediaMixer to StreamSession H.264 / Opus RTMP loopback and statistics");
}

sealed class StartObserver(StreamSession session) : IStreamPlaybackObserver
{
    public StreamPlaybackState? State { get; private set; }
    public void OnInputStreamStarted() => State = session.PlaybackState;
    public void OnVideoFrame(TimeSpan presentationTime) { }
    public void OnAudioBuffer(TimeSpan presentationTime, ReadOnlySpan<short> samples, int sampleRate, int channels) { }
}

sealed class SampleProgress : IProgress<StreamSessionRecordingState>
{
    public TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public void Report(StreamSessionRecordingState value)
    {
        if (value.LatestSample?.Media?.Encoding?.Total.VideoBytes == 5) Ready.TrySetResult();
    }
}

sealed class Source(byte marker, Action disposed) : IStreamPlayback
{
    public ScreenFrame GetVideo() => new(new byte[] { marker, 16, 16, 16, 128, 128 }, 2, 2);
    public ScreenAudioFrame? GetAudio(long firstSample, int samplesPerChannel) => null;
    public ValueTask DisposeAsync() { disposed(); return ValueTask.CompletedTask; }
}

sealed class Publisher(Func<bool, ConnectionStatistics>? read = null) : IStreamSession, IConnectionStatisticsSource
{
    readonly TaskCompletionSource done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task Completion => done.Task;
    public Task PublishAsync(StreamPublishFormat format, CancellationToken cancellation) => Task.CompletedTask;
    public Task<bool> SendVideoAsync(StreamSample sample, CancellationToken cancellation) => Task.FromResult(true);
    public Task SendAudioAsync(StreamSample sample, CancellationToken cancellation) => Task.CompletedTask;
    public ConnectionStatistics GetStatistics(bool resetInterval = false) =>
        read?.Invoke(resetInterval) ?? new(default, default, TimeSpan.FromSeconds(1));
    public Task CloseAsync(CancellationToken cancellation) { done.TrySetResult(); return Task.CompletedTask; }
    public void Dispose() => done.TrySetResult();
}

sealed class TrackingDecoder : IVideoDecoderFactory
{
    public string Identifier => "fixture-vp8";
    public IReadOnlyCollection<VideoStreamCodec> Codecs => [VideoStreamCodec.Vp8];
    public bool IsAvailable(VideoStreamCodec codec) => codec == VideoStreamCodec.Vp8;
    public TaskCompletionSource<byte[]> Picture { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public IVideoDecoder Create(VideoStreamCodec codec, VideoDecoderOutput output) => new Decoder(this);
    sealed class Decoder(TrackingDecoder owner) : IVideoDecoder
    {
        public void Push(ReadOnlySpan<byte> data, TimeSpan presentationTime, TimeSpan? decodeTime = null) =>
            owner.Picture.TrySetResult(data.ToArray());
        public void Drain() { }
        public void Reset() { }
        public void Dispose() { }
    }
}
