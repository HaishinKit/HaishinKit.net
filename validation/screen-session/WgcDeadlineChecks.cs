using System.Runtime.InteropServices;
using HaishinKit.Mixer.Devices;
using HaishinKit.Mixer.Devices.WindowsGraphicsCapture;
using static HaishinKit.Mixer.Devices.WindowsGraphicsCapture.WgcInterop;
using Size = HaishinKit.Mixer.Devices.WindowsGraphicsCapture.WgcInterop.Size;

internal static class WgcDeadlineChecks
{
    private sealed class Clock : TimeProvider
    {
        internal long Milliseconds;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Milliseconds;
    }

    private static readonly Size Initial = new(4, 4), Portrait = new(4, 6);
    private static readonly byte[] Pixels = new byte[4 * 6 * 4];

    private static void ExpectTimeout(WgcSource source)
    {
        try { source.Update(Pixels); }
        catch (TimeoutException) when (!source.Ready) { return; }
        throw new Exception("Missing WGC timeout or a late frame became ready.");
    }

    internal static async Task RunAsync()
    {
        foreach (var canvas in new Size?[] { null, Initial })
        {
            foreach (int arrival in new[] { 9_999, 10_000, 10_001 })
            foreach (bool duringCopy in new[] { false, true })
            {
                var clock = new Clock();
                var wait = new WgcFrameWait(clock, default);
                var gpu = new CaptureDevice11();
                using var window = new WgcSource(gpu, wait, 1, canvas, null);
                clock.Milliseconds = 9_998;
                if (duringCopy)
                {
                    Frames.Enqueue(Portrait); // The older frame must also be released.
                    gpu.Copy = () => { clock.Milliseconds = arrival; return true; };
                }
                else OnPoll = () => clock.Milliseconds = arrival;
                Frames.Enqueue(Initial);
                if (arrival >= 10_000) ExpectTimeout(window);
                else
                {
                    if (!window.Update(Pixels) || !window.Ready) throw new Exception("Dropped an on-time frame.");
                    wait.Complete();
                    clock.Milliseconds += 60_000;
                    if (window.Update(Pixels) || !window.Ready) throw new Exception("Static window lost its frame.");
                    gpu.Copy = () => true;
                    Resize(window, Portrait);
                    clock.Milliseconds += 9_999;
                    Frames.Enqueue(Portrait);
                    if (!window.Update(Pixels) || !window.Ready || window.Canvas != (canvas ?? Portrait))
                        throw new Exception("Failed to resume after an idle resize.");
                    wait.Complete();
                    Resize(window, Initial);
                    int starts = Starts;
                    OnPoll = () => clock.Milliseconds += 10_000;
                    ExpectTimeout(window);
                    if (Starts != starts) throw new Exception("Restarted an expired resize.");
                }
            }
            CheckReleased();
            CheckResizeRetries(canvas);
            CheckReleased();
        }

        var expired = new Clock();
        using (var window = new WgcSource(new(), new(expired, default), 1, null, null))
        {
            expired.Milliseconds = 10_000;
            OnPoll = () => throw new Exception("Polled an expired source.");
            ExpectTimeout(window);
            OnPoll = null;
        }
        foreach (bool stale in new[] { false, true })
        {
            var clock = new Clock();
            var gpu = new CaptureDevice11 { Copy = () => { clock.Milliseconds = 10_000; return false; } };
            using var window = new WgcSource(gpu, new(clock, default), 1, null, null);
            if (stale) Frames.Enqueue(Initial);
            else OnPoll = () => clock.Milliseconds = 10_000;
            ExpectTimeout(window);
        }
        CheckReleased();
        foreach (bool replace in new[] { false, true }) CheckDesktop(replace);
        CheckReleased();
        foreach (bool disconnect in new[] { false, true }) await CheckCancellation(disconnect);
        CheckReleased();
        Console.WriteLine("PASS: synthetic WGC deadlines, idle, resize retry, monitor changes, cancellation and handle release.");
    }

    private static void Resize(WgcSource source, Size size)
    {
        Frames.Enqueue(size);
        if (source.Update(Pixels) || source.Ready) throw new Exception("Published a resize notification.");
    }

    private static void CheckResizeRetries(Size? canvas)
    {
        var clock = new Clock();
        using var window = new WgcSource(new(), new(clock, default), 1, canvas, null);
        int initialStarts = Starts;
        clock.Milliseconds = 8_000;
        Resize(window, Portrait);
        clock.Milliseconds = 9_000;
        Resize(window, Initial);
        clock.Milliseconds = 9_300;
        if (window.Update(Pixels) || Starts != initialStarts) throw new Exception("Early resize retry.");
        clock.Milliseconds++;
        if (window.Update(Pixels) || Starts != initialStarts + 1) throw new Exception("Missing resize retry.");
        clock.Milliseconds = 9_999;
        if (window.Update(Pixels) || Starts != initialStarts + 1) throw new Exception("Repeated resize retry.");
        Frames.Enqueue(Initial);
        OnPoll = () => clock.Milliseconds++;
        ExpectTimeout(window);
    }

    private static void CheckDesktop(bool replace)
    {
        var clock = new Clock();
        var wait = new WgcFrameWait(clock, default);
        var gpu = new CaptureDevice11();
        var area = new CaptureRect(0, 0, 4, 4);
        using var first = new WgcSource(gpu, wait, 1, Initial, area);
        Frames.Enqueue(Initial);
        if (!first.Update(Pixels)) throw new Exception("Missing first monitor.");
        clock.Milliseconds = 9_000;
        if (replace)
        {
            Frames.Enqueue(Portrait);
            if (first.Update(Pixels) || !first.MonitorChanged) throw new Exception("Missed monitor resize.");
            first.Dispose();
        }
        using var second = new WgcSource(gpu, wait, 2, Initial, area);
        Frames.Enqueue(Initial);
        OnPoll = () => clock.Milliseconds = 10_000;
        ExpectTimeout(second);
    }

    private static async Task CheckCancellation(bool disconnect)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var device = new MediaDevice("window:test", "Test", MediaDeviceKind.Screen);
        int runs = 0;
        await using var session = MediaDeviceSession.Video(MediaDeviceKind.Screen, _ => throw new Exception(), (_, _, token) =>
        {
            var clock = new Clock();
            var gpu = new CaptureDevice11();
            using var window = new WgcSource(gpu, new(clock, token), 1, null, null);
            if (++runs == 1)
            {
                Frames.Enqueue(Initial);
                gpu.Copy = () =>
                {
                    entered.SetResult();
                    if (!token.WaitHandle.WaitOne(5000)) throw new Exception("Stop did not reach WGC.");
                    clock.Milliseconds = 10_000;
                    if (disconnect) throw new COMException("WGC stopped.");
                    return true;
                };
            }
            else Window.Stopped = true;
            window.Update(Pixels);
            throw new Exception("WGC ignored cancellation or window closure.");
        });
        await session.SwitchAsync(device);
        var worker = session.Completion;
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await session.SwitchAsync(null);
        await worker;
        CheckReleased();
        await session.SwitchAsync(device);
        try { await session.Completion; }
        catch (IOException) when (runs == 2) { return; }
        throw new Exception("Lost the window closure error after restart.");
    }
}
