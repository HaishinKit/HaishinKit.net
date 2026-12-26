using System.Reflection;
using System.Runtime.InteropServices;
using HaishinKit.Mixer.Devices;

static partial class AudioRuntimeChecks
{
    delegate void ReadPcm(Action<short[]> receive, CancellationToken token, Action<Action<short[]>> capture,
        Action interrupt, TimeProvider clock, CancellationToken disconnected = default);
    static readonly ReadPcm ReadMicrophone = typeof(MediaDeviceSession).Assembly
        .GetType("HaishinKit.Mixer.Devices.MicrophoneTimeout", true)!
        .GetMethod("Read", BindingFlags.Static | BindingFlags.NonPublic)!.CreateDelegate<ReadPcm>();

    sealed class MicrophoneClock : TimeProvider, ITimer
    {
        long ticks;
        TimerCallback tick = null!;
        object? state;
        public TimeSpan Due { get; private set; }
        public bool Disposed { get; private set; }
        public Func<ValueTask>? Drain { get; init; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => ticks;
        public override ITimer CreateTimer(TimerCallback callback, object? value, TimeSpan dueTime, TimeSpan period)
        {
            Check(tick == null && dueTime == global::System.Threading.Timeout.InfiniteTimeSpan);
            tick = callback;
            state = value;
            Change(dueTime, period);
            return this;
        }
        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            Check(!Disposed && period == global::System.Threading.Timeout.InfiniteTimeSpan);
            Due = dueTime;
            return true;
        }
        public void Advance(double elapsed, bool dispatch = true)
        {
            ticks += TimeSpan.FromMilliseconds(elapsed).Ticks;
            if (dispatch) tick(state); // Includes callbacks queued before Change.
        }
        public void Dispose() => Disposed = true;
        public ValueTask DisposeAsync() { Dispose(); return Drain?.Invoke() ?? default; }
    }

    static void CheckMicrophoneTimerLifetime()
    {
        var clock = new MicrophoneClock();
        ReadMicrophone(_ => { }, default, deliver =>
        {
            short[] block = [0, 0];
            for (int i = 0; i < 128; ++i) deliver(block);
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 1024; ++i) deliver(block);
            Check(GC.GetAllocatedBytesForCurrentThread() == before);
        }, () => Check(false), clock);
        Check(clock.Disposed);

        // Hold the native interrupt until the worker starts draining the timer.
        using var entered = new ManualResetEventSlim();
        using var draining = new ManualResetEventSlim();
        Task callback = Task.CompletedTask;
        var failure = new IOException("Interrupt failed during shutdown.");
        var blocked = new MicrophoneClock { Drain = () => { draining.Set(); return new(callback); } };
        try
        {
            ReadMicrophone(_ => Check(false), default, _ =>
            {
                callback = Task.Run(() => blocked.Advance(10_000));
                Check(entered.Wait(Timeout));
                throw new COMException("Read interrupted");
            }, () =>
            {
                entered.Set();
                Check(draining.Wait(Timeout));
                throw failure;
            }, blocked);
            throw new InvalidOperationException("Lost the in-flight interrupt.");
        }
        catch (TimeoutException error) when (ReferenceEquals(error.InnerException, failure)) { }
        Check(blocked.Disposed && callback.IsCompletedSuccessfully);
        Console.WriteLine("PASS microphone timer reuse, allocation-free rearming and draining an in-flight interrupt.");
    }

    static async Task MicrophoneTimeouts()
    {
        CheckMicrophoneTimerLifetime();
        foreach (int blocks in new[] { 0, 2 })
        foreach (bool delayed in new[] { false, true })
        {
            var clock = new MicrophoneClock();
            int deliveries = 0, interrupts = 0;
            clock.Advance(30_000, false); // Device setup precedes the first deadline.
            try
            {
                ReadMicrophone(pcm =>
                {
                    Check(pcm is [0, 0]);
                    deliveries++;
                    clock.Advance(12_000); // Receiver time is outside the wait.
                }, default, deliver =>
                {
                    for (int i = 0; i <= blocks; ++i)
                    {
                        int limit = i == 0 ? 10_000 : 5_000;
                        Check(clock.Due == TimeSpan.FromMilliseconds(limit));
                        clock.Advance(limit - 0.5); // Round the remaining fractional millisecond up.
                        deliver([]);
                        Check(clock.Due == TimeSpan.FromMilliseconds(1) && interrupts == 0);
                        if (i < blocks) deliver([0, 0]);
                    }
                    clock.Advance(0.5, !delayed);
                    if (delayed || blocks > 0) deliver([1, 1]); // Reject the late block.
                    else throw new COMException("Interrupted ReadSample");
                }, () => interrupts++, clock);
                throw new InvalidOperationException("Expected a microphone timeout.");
            }
            catch (TimeoutException error) { Check(error.Message.Contains("stopped producing audio") == (blocks > 0)); }
            Check(clock.Disposed && deliveries == blocks && interrupts == (delayed ? 0 : 1));
        }

        foreach (bool requested in new[] { false, true })
        foreach (bool expired in new[] { false, true })
        {
            using var stop = new CancellationTokenSource();
            using var device = new CancellationTokenSource();
            var clock = new MicrophoneClock();
            var decided = requested ? stop : device;
            int interrupts = 0;
            try
            {
                ReadMicrophone(_ => Check(false), stop.Token, deliver =>
                {
                    if (expired)
                    {
                        clock.Advance(10_000);
                        device.Cancel();
                        if (requested) stop.Cancel();
                        throw new COMException("Device shutdown");
                    }
                    decided.Cancel();
                    clock.Advance(10_000);
                    deliver([1, 1]);
                }, () => interrupts++, clock, device.Token);
                throw new InvalidOperationException("Lost a stop or disconnect at the deadline.");
            }
            catch (OperationCanceledException ex) when (ex.CancellationToken == decided.Token) { }
            Check(clock.Disposed && interrupts == (expired ? 1 : 0));
        }

        var disconnected = new IOException("Microphone removed");
        var loss = new MicrophoneClock();
        try
        {
            ReadMicrophone(_ => { }, default, _ => throw disconnected, () => Check(false), loss);
            throw new InvalidOperationException("Lost a microphone disconnect.");
        }
        catch (IOException error) when (ReferenceEquals(error, disconnected)) { Check(loss.Disposed); }

        var bridge = new EntryPointNotFoundException("Missing native stop");
        var broken = new MicrophoneClock();
        try
        {
            ReadMicrophone(_ => { }, default, _ => broken.Advance(10_000), () => throw bridge, broken);
            throw new InvalidOperationException("Lost a microphone interrupt failure.");
        }
        catch (TimeoutException error) when (ReferenceEquals(error.InnerException, bridge)) { Check(broken.Disposed); }

        // A fake blocking driver exercises the real session, track and timer lifetime.
        var mic = new MediaDevice("fixture:blocked", "Fixture", MediaDeviceKind.Microphone);
        var ready = new TaskCompletionSource<MicrophoneClock>(TaskCreationOptions.RunContinuationsAsynchronously);
        MediaDeviceSession? session = null;
        MediaDeviceSession Open(Action<short[]> receive) => session = MediaDeviceSession.Microphone(receive, (_, push, token) =>
        {
            var clock = new MicrophoneClock();
            using var interrupt = CancellationTokenSource.CreateLinkedTokenSource(token);
            ReadMicrophone(push, token, deliver =>
            {
                deliver([0, 0]);
                ready.SetResult(clock);
                Check(interrupt.Token.WaitHandle.WaitOne(Timeout));
                interrupt.Token.ThrowIfCancellationRequested();
            }, interrupt.Cancel, clock);
        });
        using var track = CreateTrack(mic, null, Open);
        short[] samples = new short[2];
        Check(track.Read(samples, false));
        var first = await ready.Task.WaitAsync(Timeout);
        Task stalled = session!.Completion;
        first.Advance(5_000);
        try { await stalled.WaitAsync(Timeout); }
        catch (TimeoutException) when (stalled.IsFaulted) { }
        Check(first.Disposed && stalled.Exception?.InnerException is TimeoutException);
        Check(ReferenceEquals(track.LastError, stalled.Exception!.InnerException) && !track.Failed);
        Check(!track.Read(samples, false) && track.Failed && ReferenceEquals(track.LastError, stalled.Exception.InnerException));

        ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        track.Failed = false;
        Check(track.Read(samples, false) && track.LastError == null);
        var second = await ready.Task.WaitAsync(Timeout);
        Task switched = session.Completion;
        ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await session.SwitchAsync(mic with { Id = "fixture:replacement" }).WaitAsync(Timeout);
        var third = await ready.Task.WaitAsync(Timeout);
        second.Advance(10_000);
        Check(second.Disposed && switched.IsCompletedSuccessfully && !session.Completion.IsCompleted);
        Task stopped = session.Completion;
        track.Stop();
        Check(third.Disposed && stopped.IsCompletedSuccessfully && track.LastError == null);
        Console.WriteLine("PASS microphone PCM deadlines, delayed timers, silence, blocking reads, callback time, retry and teardown.");
    }
}
