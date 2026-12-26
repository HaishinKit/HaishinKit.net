using System.Reflection;
using HaishinKit.Mixer.Audio;
using HaishinKit.Mixer.Devices;

static partial class AudioRuntimeChecks
{
    delegate void PlayPcm(Func<CancellationToken, short[]> next, string backend, Func<short[], int, int, int, int> write,
        int maxFrames);
    delegate IDisposable LinkStop(CancellationToken session, bool playback, out CancellationTokenSource device);
    static readonly Type SpeakerSourceType = typeof(MediaDeviceSession).Assembly
        .GetType("HaishinKit.Mixer.Audio.SpeakerSource", true)!;
    static readonly LinkStop LinkDevice = SpeakerSourceType
        .GetMethod("LinkDevice", BindingFlags.Static | BindingFlags.NonPublic)!.CreateDelegate<LinkStop>();

    static (Action Notify, Action WaitAfterClose, Action<string> ThrowDisconnected, PlayPcm RunBlocking) DeviceDisconnect(
        CancellationToken session, bool playback, CancellationTokenSource device)
    {
        var type = SpeakerSourceType.GetNestedType("DeviceDisconnect", BindingFlags.NonPublic)!;
        var instance = Activator.CreateInstance(type, session, playback, device);
        T Bind<T>(string name) where T : Delegate => type.GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!
            .CreateDelegate<T>(instance);
        return (Bind<Action>("Notify"), Bind<Action>("WaitAfterClose"), Bind<Action<string>>("ThrowDisconnected"),
            Bind<PlayPcm>("RunBlocking"));
    }

    enum StopAt { BeforeRequest, Provider, EmptyBlock, LegacyRetry, FirstWrite }

    static void SpeakerStops()
    {
        foreach (var (backend, limit) in new[] { ("CoreAudio", 960), ("PipeWire", int.MaxValue) })
        foreach (var when in Enum.GetValues<StopAt>())
        {
            using var session = new CancellationTokenSource();
            using var resume = new ManualResetEventSlim();
            Task dispatch = Task.CompletedTask;
            int requests = 0, writes = 0, notified = 0;
            var callbackError = new IOException("Provider cancellation failed");
            try
            {
                using var link = LinkDevice(session.Token, true, out var device);
                // The parent dispatch must outlive stream disposal, as it can in Play.
                session.Token.Register(() => Check(resume.Wait(Timeout)));
                if (when == StopAt.BeforeRequest) dispatch = session.CancelAsync();
                var disconnect = DeviceDisconnect(session.Token, true, device);
                disconnect.RunBlocking(token =>
                {
                    Check(++requests == 1 && token == device.Token);
                    token.Register(() =>
                    {
                        notified++;
                        if (when == StopAt.EmptyBlock) throw callbackError;
                    });
                    if (when is StopAt.Provider or StopAt.EmptyBlock) dispatch = session.CancelAsync();
                    if (when == StopAt.EmptyBlock) return [];
                    return new short[1920 * 2];
                }, backend, (_, offset, frames, timeoutMs) =>
                {
                    Check(++writes == 1 && offset == 0 && frames == Math.Min(1920, limit) && timeoutMs == 3000);
                    Check(when is StopAt.FirstWrite or StopAt.LegacyRetry);
                    dispatch = session.CancelAsync();
                    if (when == StopAt.LegacyRetry) throw new EntryPointNotFoundException();
                    return 1;
                }, limit);
                if (when == StopAt.EmptyBlock)
                {
                    // A native disconnect caused by stop must leave the pending callback on the parent.
                    disconnect.Notify();
                    disconnect.WaitAfterClose();
                    try { disconnect.ThrowDisconnected("Unexpected disconnect."); throw new InvalidOperationException("Lost the stop."); }
                    catch (OperationCanceledException error) when (error.CancellationToken == session.Token) { }
                }
                Check(session.IsCancellationRequested && !device.IsCancellationRequested);
                Check(requests == (when == StopAt.BeforeRequest ? 0 : 1));
                Check(writes == (when is StopAt.FirstWrite or StopAt.LegacyRetry ? 1 : 0));
            }
            finally
            {
                resume.Set();
                try { dispatch.GetAwaiter().GetResult(); Check(when != StopAt.EmptyBlock); }
                catch (AggregateException error) when (when == StopAt.EmptyBlock)
                {
                    Check(ReferenceEquals(error.Flatten().InnerExceptions.Single(), callbackError));
                }
            }
            Check(notified == requests);
        }

        // A normal close unregisters, and a disconnect followed by a session
        // stop must not deliver the provider callback a second time.
        foreach (bool disconnect in new[] { false, true })
        {
            using var session = new CancellationTokenSource();
            int notified = 0;
            using (LinkDevice(session.Token, true, out var device))
            {
                device.Token.Register(() => notified++);
                if (disconnect) device.CancelAsync().GetAwaiter().GetResult();
            }
            session.Cancel();
            Check(notified == (disconnect ? 1 : 0));
        }

        using var disconnected = new CancellationTokenSource();
        int samples = 0, probes = 0;
        DeviceDisconnect(default, true, disconnected).RunBlocking(_ => new short[1921 * 2], "CoreAudio",
            (pcm, offset, frames, timeoutMs) =>
            {
                Check(offset == samples && frames == Math.Min(960, (pcm.Length - offset) / 2));
                if (timeoutMs != 0) { probes++; throw new EntryPointNotFoundException(); }
                samples += frames * 2;
                if (samples == pcm.Length) disconnected.Cancel();
                return 1;
            }, 960);
        Check(probes == 1 && samples == 1921 * 2);

        // An explicit stop cannot hide a failed native transfer.
        foreach (var (backend, limit) in new[] { ("CoreAudio", 960), ("PipeWire", int.MaxValue) })
        {
            using var stop = new CancellationTokenSource();
            using var link = LinkDevice(stop.Token, true, out var device);
            try
            {
                DeviceDisconnect(stop.Token, true, device).RunBlocking(_ => [0, 0], backend,
                    (_, _, _, _) => { stop.Cancel(); return -1; }, limit);
                throw new InvalidOperationException("Expected the transfer failure.");
            }
            catch (IOException error) when (error.Message == $"{backend} speaker transfer failed (-1).") { }
        }
        Console.WriteLine("PASS CoreAudio and PipeWire delayed stop, provider notification, partial writes, legacy retry, disconnect and failure handling.");
    }

    static async Task PendingSpeakerFailure(string backend, bool stop, Exception failure)
    {
        var pending = new TaskCompletionSource<Action>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var monitor = new AudioMonitorOutput((_, next, session) =>
        {
            using var link = LinkDevice(session, true, out var device);
            var disconnect = DeviceDisconnect(session, true, device);
            try
            {
                disconnect.RunBlocking(token =>
                {
                    pending.SetResult(disconnect.Notify);
                    try { return next(token); }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { throw failure; }
                }, backend, (_, _, _, _) => throw new InvalidOperationException("Unexpected write."),
                    backend == "CoreAudio" ? 960 : int.MaxValue);
            }
            finally { disconnect.WaitAfterClose(); }
            disconnect.ThrowDisconnected($"{backend} disconnected.");
        });
        await monitor.SetAsync(new("fixture:speaker", backend, MediaDeviceKind.Speaker));
        Task worker = monitor.Completion;
        var notify = await pending.Task.WaitAsync(Timeout);
        if (stop) await monitor.SetAsync(null).WaitAsync(Timeout);
        else notify();
        if (stop || failure is not (IOException or OperationCanceledException)) await ExpectFailure(worker, failure);
        else
        {
            try { await worker.WaitAsync(Timeout); throw new InvalidOperationException("Lost the disconnect."); }
            catch (IOException error) when (error.Message == $"{backend} disconnected.")
            {
                Check(ReferenceEquals(monitor.LastError, error));
            }
        }
    }

    static async Task SpeakerDisconnects()
    {
        foreach (string backend in new[] { "CoreAudio", "PipeWire" })
        {
            await PendingSpeakerFailure(backend, false, new IOException("Provider cleanup failed."));
            await PendingSpeakerFailure(backend, false, new OperationCanceledException());
            await PendingSpeakerFailure(backend, true, new IOException("Provider cleanup failed."));
            await PendingSpeakerFailure(backend, false, new InvalidOperationException("Provider failed."));
        }
        foreach (var (backend, result, stop) in new[] {
            ("CoreAudio", 0, false), ("CoreAudio", -1, false), ("PipeWire", 0, false), ("PipeWire", -1, false),
            ("PipeWire", 0, true) })
        {
            using var release = new ManualResetEventSlim();
            var closing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var notifying = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int callbacks = 0;
            await using var monitor = new AudioMonitorOutput((_, next, session) =>
            {
                using var link = LinkDevice(session, true, out var device);
                var disconnect = DeviceDisconnect(session, true, device);
                try
                {
                    disconnect.RunBlocking(token =>
                    {
                        token.Register(() =>
                        {
                            notifying.SetResult();
                            Check(release.Wait(Timeout));
                            Interlocked.Increment(ref callbacks);
                            throw new InvalidOperationException("Secondary cancellation failure.");
                        });
                        return next(token);
                    }, backend, (_, _, _, _) =>
                    {
                        disconnect.Notify();
                        disconnect.Notify(); // Must not replace the in-flight task with a completed one.
                        return result;
                    }, backend == "CoreAudio" ? 960 : int.MaxValue);
                }
                finally
                {
                    closing.SetResult();
                    disconnect.WaitAfterClose();
                    Check(Volatile.Read(ref callbacks) == 1);
                }
                disconnect.ThrowDisconnected($"{backend} disconnected.");
            });
            await monitor.SetAsync(new("fixture:speaker", backend, MediaDeviceKind.Speaker));
            Task worker = monitor.Completion, stopping = Task.CompletedTask;
            monitor.Push([1, 1]);
            try
            {
                await Task.WhenAll(notifying.Task, closing.Task).WaitAsync(Timeout);
                if (stop) stopping = monitor.SetAsync(null);
                Check(!worker.IsCompleted && (!stop || !stopping.IsCompleted));
            }
            finally { release.Set(); }
            try { await worker.WaitAsync(Timeout); throw new InvalidOperationException("Lost the device failure."); }
            catch (IOException error)
            {
                Check(error.Message == (result == 0 ? $"{backend} disconnected." : $"{backend} speaker transfer failed (-1)."));
                Check(stop || ReferenceEquals(monitor.LastError, error));
            }
            await stopping.WaitAsync(Timeout);
            Check(callbacks == 1);
        }

        // A microphone still propagates notification errors.
        using var microphone = LinkDevice(default, false, out var capture);
        var lost = DeviceDisconnect(default, false, capture);
        var original = new IOException("Capture callback failed.");
        capture.Token.Register(() => throw original);
        lost.Notify();
        try { lost.WaitAfterClose(); throw new InvalidOperationException("Lost the capture notification failure."); }
        catch (AggregateException error) when (ReferenceEquals(error.InnerException, original)) { }
        Console.WriteLine("PASS: speaker disconnects take precedence over provider I/O and cancellation, preserve write failures and survive a later stop.");
    }
}
