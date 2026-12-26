using System.Reflection;
using System.Runtime.InteropServices;
using HaishinKit.Mixer.Devices;
using HaishinKit.Mixer.Screens;

// Run the XComposite worker with synthetic native calls. No libhkx11, DISPLAY or screen access.
internal static class X11WindowValidation
{
    const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Static;
    static readonly MediaDevice Window = new("window:test", "Synthetic", MediaDeviceKind.Screen);
    static readonly SemaphoreSlim Readers = (SemaphoreSlim)typeof(X11WindowCapture).GetField("readers", Private)!.GetValue(null)!;
    static readonly Action<(int, int)?, int, Action<ScreenFrame>, CancellationToken, Func<Delegate, int>, TimeProvider> Read =
        typeof(X11WindowCapture).GetMethod("ReadFrames", Private)!.CreateDelegate<
            Action<(int, int)?, int, Action<ScreenFrame>, CancellationToken, Func<Delegate, int>, TimeProvider>>();

    static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    sealed class Clock : TimeProvider, ITimer
    {
        public readonly TaskCompletionSource Armed = Signal(), Disarmed = Signal();
        TimerCallback fire = null!;
        object? arg;
        long ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Volatile.Read(ref ticks);
        public void Advance(int milliseconds) => Interlocked.Add(ref ticks, TimeSpan.FromMilliseconds(milliseconds).Ticks);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan due, TimeSpan period)
        {
            if (due != TimeSpan.FromSeconds(10) || period != Timeout.InfiniteTimeSpan)
                throw new Exception("Wrong first-frame deadline.");
            fire = callback;
            arg = state;
            Armed.SetResult();
            return this;
        }
        public void Expire() => fire(arg); // A queued timer callback can run after disposal.
        public bool Change(TimeSpan due, TimeSpan period) => throw new NotSupportedException();
        public void Dispose() => Disarmed.TrySetResult();
        public ValueTask DisposeAsync() { Dispose(); return default; }
    }

    static int Emit(Delegate publish)
    {
        var pin = GCHandle.Alloc(new byte[16], GCHandleType.Pinned);
        try { return (int)publish.DynamicInvoke(pin.AddrOfPinnedObject(), 2, 2)!; }
        finally { pin.Free(); }
    }

    static MediaDeviceSession Session(Clock clock, Func<Delegate, int> capture, Action<ScreenFrame> receive) =>
        MediaDeviceSession.Video(MediaDeviceKind.Screen, receive, (_, sink, token) =>
            Read((4, 4), 30, sink, token, capture, clock));

    internal static async Task RunAsync()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = limit.Token;
        int slots = Readers.CurrentCount;
        // A busy thread pool can deliver the timer after the dedicated XCB thread
        // has already received the first frame or failed. Advance time without firing it.
        foreach (int delay in new[] { 9999, 10000, 11000 })
        foreach (bool emit in new[] { true, false })
        {
            var clock = new Clock();
            var result = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            int frames = 0;
            await using var session = Session(clock, publish =>
            {
                clock.Armed.Task.Wait(token);
                clock.Advance(delay);
                if (!emit) return -1;
                result.SetResult(Emit(publish));
                return 0;
            }, _ => frames++);
            await session.SwitchAsync(Window);
            bool inTime = delay < 10000;
            try
            {
                await session.Completion.WaitAsync(token);
                if (!emit || !inTime) throw new Exception($"Unexpected window success at {delay} ms.");
            }
            catch (IOException) when (!emit && inTime) { }
            catch (TimeoutException) when (!inTime) { }
            int expected = emit && inTime ? 1 : 0;
            if ((emit && await result.Task.WaitAsync(token) != expected) || frames != expected)
                throw new Exception($"Incorrect window delivery at {delay} ms with a delayed timer.");
            if (!SpinWait.SpinUntil(() => Readers.CurrentCount == slots, 2000))
                throw new Exception("Delayed timer leaked a reader slot.");
        }

        foreach (bool cancel in new[] { false, true })
        {
            var clock = new Clock();
            var entered = Signal();
            var late = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var release = new ManualResetEventSlim();
            int frames = 0;
            await using var session = Session(clock, publish =>
            {
                entered.SetResult();
                release.Wait(token);
                late.SetResult(Emit(publish));
                return -1;
            }, _ => frames++);
            await session.SwitchAsync(Window);
            var worker = session.Completion;
            try
            {
                await Task.WhenAll(entered.Task, clock.Armed.Task).WaitAsync(token);
                if (worker.IsCompleted) throw new Exception("Premature window timeout.");
                if (cancel)
                {
                    var stop = session.SwitchAsync(null);
                    clock.Expire();
                    await stop.WaitAsync(token);
                    await worker;
                }
                else
                {
                    clock.Expire();
                    try { await worker.WaitAsync(token); throw new Exception("Missing window timeout."); }
                    catch (TimeoutException) { }
                }
                if (!clock.Disarmed.Task.IsCompleted || Readers.CurrentCount != slots - 1)
                    throw new Exception("Detached capture leaked a timer or released its reader slot early.");
                // A new reader can start while the old XCB request is still blocked.
                await using var retry = Session(new Clock(), publish => Emit(publish) == 1 ? 0 : -1, _ => frames++);
                await retry.SwitchAsync(Window);
                await retry.Completion.WaitAsync(token);
            }
            finally { release.Set(); }
            if (await late.Task.WaitAsync(token) != 0 || frames != 1 ||
                !SpinWait.SpinUntil(() => Readers.CurrentCount == slots, 2000))
                throw new Exception("Late window callback escaped or detached reader slot leaked.");
        }

        foreach (bool stopInReceiver in new[] { true, false })
        {
            var clock = new Clock();
            var entered = Signal();
            var published = Signal();
            using var release = new ManualResetEventSlim();
            using var idle = new ManualResetEventSlim();
            await using var session = Session(clock, publish =>
            {
                Emit(publish);
                published.SetResult();
                idle.Wait(token);
                return 0;
            }, frame =>
            {
                if (frame is not { Width: 4, Height: 4 }) throw new Exception("Resize failed.");
                entered.SetResult();
                release.Wait(token);
            });
            await session.SwitchAsync(Window);
            var worker = session.Completion;
            try
            {
                await Task.WhenAll(entered.Task, clock.Armed.Task).WaitAsync(token);
                clock.Expire();
                await clock.Disarmed.Task.WaitAsync(token);
                if (stopInReceiver)
                {
                    var stop = session.SwitchAsync(null);
                    if (stop.IsCompleted) throw new Exception("Stop failed to drain a callback.");
                    release.Set();
                    await stop.WaitAsync(token);
                }
                else
                {
                    release.Set();
                    await published.Task.WaitAsync(token);
                    clock.Expire();
                    if (worker.IsCompleted) throw new Exception("Unexpected post-frame timeout.");
                }
            }
            finally { release.Set(); idle.Set(); }
            await worker.WaitAsync(token);
            if (!SpinWait.SpinUntil(() => Readers.CurrentCount == slots, 2000))
                throw new Exception("Window reader leaked after the first frame.");
        }

        var failure = new InvalidOperationException("Synthetic receiver failure");
        foreach (bool beforeFrame in new[] { false, true })
        {
            await using var session = Session(new Clock(), publish => beforeFrame ? -1 : Emit(publish), _ => throw failure);
            await session.SwitchAsync(Window);
            try { await session.Completion.WaitAsync(token); throw new Exception("Missing capture failure."); }
            catch (IOException) when (beforeFrame) { }
            catch (InvalidOperationException error) when (ReferenceEquals(error, failure)) { }
        }
        Console.WriteLine("PASS: X11 window deadline, cancellation, late callback, retry, drain, idle, errors and reader slots.");
    }
}
