using System.Diagnostics;
using HaishinKit.Mixer.Devices;

if (args is ["--pulse-stub", var library])
{
    PulsePlaybackChecks.Run(library);
    return;
}
if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
if (args.Length == 0)
{
    var mic = new MediaDevice("input", "Input", MediaDeviceKind.Microphone);
    var speaker = new MediaDevice("output", "Output", MediaDeviceKind.Speaker);
    foreach (var (sources, inputId, outputId) in new (MediaDevice[], string, string)[]
    {
        ([], "pulse:input", "pulse:output"),
        ([mic], "pw:input", "pulse:output"),
        ([speaker], "pulse:input", "pw:output"),
        ([mic, speaker], "pw:input", "pw:output")
    })
    {
        int calls = 0;
        var selected = LinuxAudioDevices.Select(sources, missing =>
        {
            calls++;
            Check(missing.SequenceEqual(new[] { mic.Kind, speaker.Kind }.Except(sources.Select(d => d.Kind))),
                "PulseAudio queried for a direction supplied by PipeWire");
            return [mic, speaker];
        }).ToArray();
        Check(calls == (sources.Length == 2 ? 0 : 1), "Unexpected PulseAudio probe");
        Check(selected.Single(d => d.Kind == MediaDeviceKind.Microphone).Id == inputId &&
              selected.Single(d => d.Kind == MediaDeviceKind.Speaker).Id == outputId, "Audio direction fallback");
        var system = MediaDevices.GetDefaultSpeaker(selected);
        Check(system?.Kind == MediaDeviceKind.Speaker && system.Id == (sources.Contains(speaker) ? "default:pw" : "default:pulse"),
            "Wrong system output backend");
    }
    Check(MediaDevices.GetDefaultSpeaker([mic with { Id = "pw:input" }]) == null, "Unexpected system output");
    Check(MediaDevices.GetDefaultSpeaker([speaker with { Id = "pulse:out" }, speaker with { Id = "pw:out" }])?.Id == "default:pw",
        "PipeWire must take precedence regardless of device order");
    Console.WriteLine("PipeWire and PulseAudio direction selection passed.");

    // Launch with a private empty runtime before libpipewire reads its environment.
    var dir = Directory.CreateTempSubdirectory("hk-audio-");
    try
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
        if (Path.GetFileName(start.FileName) == "dotnet") start.ArgumentList.Add(typeof(Program).Assembly.Location);
        start.ArgumentList.Add("--offline");
        start.Environment["PIPEWIRE_RUNTIME_DIR"] = dir.FullName;
        start.Environment["PIPEWIRE_REMOTE"] = "hk-offline";
        using var child = Process.Start(start)!;
        await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Check(child.ExitCode == 0, "Unavailable PipeWire");
    }
    finally { dir.Delete(); }
    return;
}
if (args is ["--offline"])
{
    Check(PipeWireAudio.ListDevices().Count == 0, "Expected no PipeWire endpoints");
    Expect<IOException>(() => PipeWireAudio.Read("missing", _ => { }, default));
    Expect<OperationCanceledException>(() => PipeWireAudio.Play("missing", _ => [], new(true)));
    Console.WriteLine("Missing PipeWire service or bridge handled.");
    return;
}

string? runtime = Environment.GetEnvironmentVariable("PIPEWIRE_RUNTIME_DIR");
if (string.IsNullOrEmpty(runtime) || args is not (["--virtual"] or ["--disconnect"] or ["--connecting"]))
    throw new InvalidOperationException("Use virtual.sh with an isolated PipeWire runtime.");

var endpoints = MediaDevices.ListDevices();
var source = endpoints.Single(d => d.Id == "pw:TestSource" && d.Kind == MediaDeviceKind.Microphone);
var sink = endpoints.Single(d => d.Id == "pw:TestSink" && d.Kind == MediaDeviceKind.Speaker);
Check(source.Name == "Test Input" && sink.Name == "Test Output", "PipeWire node descriptions");
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
if (args is ["--connecting"])
{
    using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
    var elapsed = Stopwatch.StartNew();
    Expect<OperationCanceledException>(() => PipeWireAudio.Read("TestSource",
        _ => throw new InvalidOperationException("Stream linked without policy"), cancel.Token));
    Check(elapsed.Elapsed < TimeSpan.FromSeconds(2), "Cancellation waited for the connection timeout");
    Console.WriteLine("Cancelled before PipeWire stream linking.");
    return;
}
if (args is ["--disconnect"])
{
    // The script stops its private server while the provider is blocked.
    Expect<IOException>(() => PipeWireAudio.Play("TestSink", token =>
    {
        File.WriteAllText(Path.Combine(runtime, "hk-stop-server"), "");
        token.WaitHandle.WaitOne();
        token.ThrowIfCancellationRequested();
        return [];
    }, timeout.Token));
    Check(File.Exists(Path.Combine(runtime, "hk-stop-server")), "Disconnected before provider started");
    Check(PipeWireAudio.ListDevices().Count == 0, "Stale nodes after disconnect");
    Console.WriteLine("Server disconnect interrupted idle playback.");
    return;
}

Expect<IOException>(() => PipeWireAudio.Read("TestSink", _ => { }, timeout.Token));
Expect<IOException>(() => PipeWireAudio.Play("no-such-node", _ => [], timeout.Token));
Expect<ArgumentException>(() => PipeWireAudio.Play("TestSink", _ => [1], timeout.Token));
using (var cancel = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token))
{
    var blocks = new List<short[]>();
    Expect<OperationCanceledException>(() => PipeWireAudio.Read("TestSource", block =>
    {
        blocks.Add(block);
        if (blocks.Count == 2) cancel.Cancel();
    }, cancel.Token));
    Check(blocks.Count == 2 && blocks.All(block => block.Length == 1920) && blocks[0] != blocks[1],
        "Independent 20 ms PCM blocks");
}

using (var cancel = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token))
{
    var failure = new IOException("Receiver cleanup failed");
    try
    {
        PipeWireAudio.Read("TestSource", _ =>
        {
            cancel.Cancel();
            throw failure;
        }, cancel.Token);
        throw new InvalidOperationException("Lost the receiver's cleanup failure");
    }
    catch (IOException error) when (ReferenceEquals(error, failure)) { }
}

foreach (var cleanup in new IOException?[] { null, new IOException("Receiver cleanup failed") })
{
    var receiving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var release = new ManualResetEventSlim();
    await using var microphone = MediaDeviceSession.Microphone(_ =>
    {
        receiving.SetResult();
        if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
        if (cleanup != null) throw cleanup;
    });
    await microphone.SwitchAsync(source);
    await receiving.Task.WaitAsync(TimeSpan.FromSeconds(5));
    Task capture = microphone.Completion;
    // Request cancellation while the receiver is still on the capture worker.
    Task stopping = microphone.SwitchAsync(null);
    release.Set();
    await stopping.WaitAsync(TimeSpan.FromSeconds(2));
    Check(cleanup == null ? capture.IsCompletedSuccessfully : ReferenceEquals(capture.Exception?.InnerException, cleanup),
        "Unexpected microphone completion during stop");
}

foreach (var cleanup in new IOException?[] { null, new IOException("PCM cleanup failed") })
{
    var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    await using var idle = MediaDeviceSession.Speaker(token =>
    {
        waiting.SetResult();
        token.WaitHandle.WaitOne();
        if (cleanup != null) throw cleanup;
        token.ThrowIfCancellationRequested();
        return [];
    });
    await idle.SwitchAsync(sink);
    await waiting.Task.WaitAsync(TimeSpan.FromSeconds(5));
    Task playing = idle.Completion;
    await idle.SwitchAsync(null).WaitAsync(TimeSpan.FromSeconds(2));
    try
    {
        await playing;
        Check(cleanup == null, "Lost the provider's cleanup failure");
    }
    catch (IOException error) when (ReferenceEquals(error, cleanup)) { }
}

// Deliberately use 1024 frames on playback and 960 on capture.
var signal = new short[2048];
for (int i = 0; i < 1024; ++i)
{
    signal[2 * i] = (short)(2000 * Math.Sin(i * Math.PI / 16));
    signal[2 * i + 1] = (short)-signal[2 * i];
}
var heard = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
await using var reader = MediaDeviceSession.Microphone(block =>
{
    for (int i = 0; i < block.Length; i += 2)
        if (block[i] > 1000 && block[i + 1] < -1000) heard.TrySetResult();
});
await using var writer = MediaDeviceSession.Speaker(_ => signal);
for (int i = 0; i < 2; i++)
{
    heard = new(TaskCreationOptions.RunContinuationsAsynchronously);
    await reader.SwitchAsync(source);
    var output = i == 0 ? sink : MediaDevices.GetDefaultSpeaker(endpoints)
        ?? throw new Exception("Missing default PipeWire output");
    await writer.SwitchAsync(output);
    Task receive = reader.Completion;
    Task send = writer.Completion;
    await Task.WhenAny(heard.Task, receive, send).WaitAsync(TimeSpan.FromSeconds(8));
    await Task.WhenAll(reader.SwitchAsync(null), writer.SwitchAsync(null)).WaitAsync(TimeSpan.FromSeconds(4));
    await Task.WhenAll(receive, send);
    Check(heard.Task.IsCompletedSuccessfully, "No stereo audio before disconnect");
}

var input = new RtmpMonitor.SceneDevice();
var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var samples = new short[2048];
for (int attempt = 0; attempt < 2; attempt++)
{
    try
    {
        await input.SwitchAsync(source, () => failed.TrySetResult());
        input.Read(samples);
        Check(samples.All(s => s == 0), "Stale microphone samples on start");
        await writer.SwitchAsync(sink);
        do
        {
            await Task.Delay(10, timeout.Token);
            Check(!failed.Task.IsCompleted, "Scene microphone failed");
            input.Read(samples);
        } while (!samples.Any(sample => sample > 500));
    }
    finally
    {
        await input.SwitchAsync(null, null);
        await writer.SwitchAsync(null);
    }
    input.Read(samples);
    Check(samples.All(s => s == 0), "Stale microphone samples after disconnect");
    Check(!failed.Task.IsCompleted, "Unexpected scene microphone failure on disconnect");
}
Console.WriteLine("PipeWire target selection, PCM framing, stereo loopback, restart and scene microphone switching passed.");

static void Expect<T>(Action action) where T : Exception
{
    try { action(); }
    catch (T) { return; }
    throw new InvalidOperationException($"Expected {typeof(T).Name}.");
}

static void Check(bool ok, string label)
{
    if (!ok) throw new InvalidOperationException(label);
}
