using HaishinKit.Mixer.Devices;

if (args is ["--mac-stub"])
{
    if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();
    await Task.Run(MacDiscoveryChecks.Run);
    return;
}

if (args is ["--windows-stub", var path])
{
#if WINDOWS
    await Task.Run(() => WindowsDiscoveryChecks.Run(path));
    return;
#else
    throw new PlatformNotSupportedException("Build net10.0-windows with -p:OS=Windows_NT to run the Windows fixture.");
#endif
}

DiscoveryChecks.Synthetic();
foreach (bool linked in new[] { false, true })
{
    await CheckCancellationFailure(linked);
    await CheckCancellationFailure(linked, replace: true);
    await CheckCancellationFailure(linked, dispose: true);
}
Console.WriteLine("PASS: device stop waits for cleanup after callback failure, preserves worker errors and permits retry.");
if (args is ["--unavailable"])
{
    await Task.Run(DiscoveryChecks.Unavailable);
    return;
}
DiscoveryChecks.Snapshot(await Task.Run(MediaDevices.DiscoverEndpoints));
if (args is ["--endpoints"]) return;

var devices = MediaDevices.ListDevices();
if (devices.Any(d => string.IsNullOrWhiteSpace(d.Id) || string.IsNullOrWhiteSpace(d.Name)) ||
    devices.DistinctBy(d => (d.Kind, d.Id)).Count() != devices.Count)
    throw new Exception("Device identifiers must be unique per kind and have labels.");
foreach (var kind in Enum.GetValues<MediaDeviceKind>())
    Console.WriteLine($"{kind}: {devices.Count(d => d.Kind == kind)}");

await using var video = MediaDeviceSession.Camera(_ => throw new Exception("Unexpected frame"));
await using var mic = MediaDeviceSession.Microphone(_ => throw new Exception("Unexpected audio"));
await using var output = MediaDeviceSession.Speaker(_ => throw new Exception("Unexpected playback"));
var invalid = new MediaDevice("invalid:device", "Invalid", MediaDeviceKind.Camera);
await Expect<ArgumentException>(video.SwitchAsync(invalid with { Kind = MediaDeviceKind.Microphone }));
foreach (var (session, kind) in new[] { (video, MediaDeviceKind.Camera), (mic, MediaDeviceKind.Microphone),
                                      (output, MediaDeviceKind.Speaker) })
{
    await session.SwitchAsync(invalid with { Kind = kind });
    await Expect<ArgumentException>(session.Completion);
    await Task.WhenAll(session.SwitchAsync(null), session.SwitchAsync(null));
    await session.DisposeAsync();
    await session.DisposeAsync();
    await Expect<ObjectDisposedException>(session.SwitchAsync(null));
}
Console.WriteLine("Device discovery, worker failure, concurrent stop and disposal passed.");

static async Task Expect<T>(Task task) where T : Exception
{
    try { await task.WaitAsync(TimeSpan.FromSeconds(5)); }
    catch (T) { return; }
    throw new Exception($"Expected {typeof(T).Name}.");
}

static async Task CheckCancellationFailure(bool linked, bool replace = false, bool dispose = false)
{
    var timeout = TimeSpan.FromSeconds(5);
    var device = new MediaDevice("fixture:first", "Speaker", MediaDeviceKind.Speaker);
    var replacement = device with { Id = "fixture:next" };
    var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
    var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var release = new ManualResetEventSlim();
    var callbackError = new IOException("Stop callback failed.");
    var workerError = new IOException("Renderer cleanup failed.");
    int replacements = 0;
    await using var session = MediaDeviceSession.Speaker(token =>
    {
        token.Register(() => { cancelled.SetResult(); throw callbackError; });
        return [0, 0];
    }, (selected, next, token) =>
    {
        if (selected == replacement) { Interlocked.Increment(ref replacements); return; }
        using var child = linked ? CancellationTokenSource.CreateLinkedTokenSource(token) : null;
        next(child?.Token ?? token);
        started.SetResult(token);
        if (!release.Wait(timeout) || !token.WaitHandle.WaitOne(0)) throw new TimeoutException();
        throw workerError;
    });

    await session.SwitchAsync(device);
    var sessionToken = await started.Task.WaitAsync(timeout);
    var worker = session.Completion;
    Task change = dispose ? session.DisposeAsync().AsTask() : session.SwitchAsync(replace ? replacement : null);
    Task? queuedSwitch = null;
    try
    {
        await cancelled.Task.WaitAsync(timeout);
        if (dispose) queuedSwitch = session.SwitchAsync(replacement);
        if (change.IsCompleted || queuedSwitch?.IsCompleted == true || session.Completion != worker)
            throw new Exception("Session released the device before its worker exited.");
    }
    finally { release.Set(); }

    try { await change.WaitAsync(timeout); throw new Exception("Lost the cancellation callback failure."); }
    catch (AggregateException error) when (error.Flatten().InnerExceptions is [var cause] && cause == callbackError) { }
    if (!worker.IsFaulted || worker.Exception?.InnerException != workerError)
        throw new Exception("Stop returned before the renderer reported its cleanup error.");
    if (!session.Completion.IsCompletedSuccessfully || replacements != 0)
        throw new Exception("Failed stop did not leave the session idle.");
    try { _ = sessionToken.WaitHandle; throw new Exception("Session left its cancellation source open."); }
    catch (ObjectDisposedException) { }

    if (queuedSwitch != null)
    {
        await Expect<ObjectDisposedException>(queuedSwitch);
        await session.DisposeAsync().AsTask().WaitAsync(timeout);
        return;
    }
    await session.SwitchAsync(replacement).WaitAsync(timeout);
    await session.Completion.WaitAsync(timeout);
    if (replacements != 1) throw new Exception("Could not restart the session after a failed stop.");
}
