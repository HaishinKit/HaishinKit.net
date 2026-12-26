#if !WINDOWS
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HaishinKit.Mixer.Screens;

namespace HaishinKit.Mixer.Devices;

public static class X11WindowCapture
{
    sealed record Target(uint Handle, uint Pid, bool Missing = false);
    static readonly ConditionalWeakTable<MediaDevice, Target> targets = new();
    static readonly SemaphoreSlim listing = new(1);
    static readonly SemaphoreSlim readers = new(8);
    public static bool IsAvailable => OperatingSystem.IsLinux() &&
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) &&
        string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")) &&
        !string.Equals(Environment.GetEnvironmentVariable("XDG_SESSION_TYPE"), "wayland", StringComparison.OrdinalIgnoreCase);

    delegate void Found(uint window, uint pid, nint title, int length);
    delegate int Frame(nint pixels, int width, int height);
    [DllImport("hkx11")] static extern int hk_windows(Found callback);
    [DllImport("hkx11")] static extern int hk_capture_window(uint window, uint pid, Frame callback);

    public static async Task<List<MediaDevice>> ListWindowsAsync(IEnumerable<MediaDevice> previous)
    {
        var snapshot = previous.ToArray();
        var known = new Dictionary<Target, MediaDevice>();
        foreach (var device in snapshot)
            if (targets.TryGetValue(device, out var target)) known[target with { Missing = false }] = device;
        if (!IsAvailable || !listing.Wait(0)) throw new InvalidOperationException();
        return await Task.Run(() =>
        {
            try
            {
                var result = new List<MediaDevice>();
                if (hk_windows((window, pid, text, length) =>
                {
                    var title = Marshal.PtrToStringUTF8(text, length)?.Trim();
                    if (string.IsNullOrWhiteSpace(title)) return;
                    var target = new Target(window, pid);
                    string label = $"X11 · {window:X} · {title}";
                    if (!known.TryGetValue(target, out var device) || device.Name != label)
                    {
                        device = new MediaDevice(device?.Id ?? $"window:{Guid.NewGuid():N}", label, MediaDeviceKind.Screen);
                        targets.Add(device, target);
                        known[target] = device;
                    }
                    if (!result.Contains(device)) result.Add(device);
                }) != 0) throw new IOException("XComposite unavailable");
                return result.OrderBy(d => d.Name).ToList();
            }
            finally { listing.Release(); }
        }).WaitAsync(TimeSpan.FromSeconds(5));
    }

    /// <summary>Keep an unavailable selection for a later refresh without allowing capture.</summary>
    public static MediaDevice Unavailable(MediaDevice device)
    {
        string prefix = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ja"
            ? "利用不可 · " : "Unavailable · ";
        if (device.Name.StartsWith(prefix, StringComparison.Ordinal)) return device;
        var missing = device with { Name = prefix + device.Name };
        if (targets.TryGetValue(device, out var target)) targets.Add(missing, target with { Missing = true });
        return missing;
    }

    internal static bool IsWindow(MediaDevice device) => targets.TryGetValue(device, out _);

    internal static bool SameWindow(MediaDevice left, MediaDevice right) =>
        targets.TryGetValue(left, out var a) && targets.TryGetValue(right, out var b) && a == b;

    internal static void Read(MediaDevice device, (int Width, int Height)? targetSize, int rate,
        Action<ScreenFrame> receive, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!IsAvailable || !targets.TryGetValue(device, out var target) || target.Missing)
            throw new IOException("X11 window capture unavailable");
        ReadFrames(targetSize, rate, receive, token,
            publish => hk_capture_window(target.Handle, target.Pid, publish), TimeProvider.System);
    }

    // XCB can block indefinitely, even during connection setup. A detached native call
    // keeps its reader slot until it exits, but must never call the receiver again.
    private static void ReadFrames((int Width, int Height)? targetSize, int rate,
        Action<ScreenFrame> receive, CancellationToken token, Func<Frame, int> capture, TimeProvider clock)
    {
        var startup = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        DesktopCapture.FrameConverter? converter = new(targetSize);
        var gate = new object();
        Action<ScreenFrame>? sink = receive;
        Exception? failure = null;
        if (!readers.Wait(0, token)) throw new IOException("X11 window capture unavailable");
        var wake = new ManualResetEventSlim();
        long started = clock.GetTimestamp();
        void ResolveStartup()
        {
            // The XCB thread can deliver a frame or report an error before an
            // overdue timer runs. Only the first event ends the startup wait.
            if (!startup.Task.IsCompleted)
                startup.TrySetResult(clock.GetElapsedTime(started) < ScreenFrameTimeout.Limit);
        }
        int Publish(nint data, int width, int height)
        {
            try
            {
                var current = Volatile.Read(ref converter);
                if (current == null || token.IsCancellationRequested) return 0;
                ResolveStartup();
                if (!startup.Task.Result) return 0;
                long start = Stopwatch.GetTimestamp();
                var frame = current.ConvertFrame(data, width, height, checked(width * 4));
                lock (gate)
                {
                    if (sink == null || token.IsCancellationRequested) return 0;
                    sink(frame);
                }
                var delay = TimeSpan.FromSeconds(1d / rate) - Stopwatch.GetElapsedTime(start);
                return delay > TimeSpan.Zero && wake.Wait(delay) ? 0 : 1;
            }
            catch (Exception e) { failure = e; return -1; }
        }
        Task<int> pending;
        try
        {
            pending = Task.Factory.StartNew(() =>
            {
                try { return capture(Publish); }
                finally
                {
                    ResolveStartup();
                    readers.Release();
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        catch { readers.Release(); wake.Dispose(); throw; }
        try
        {
            using (clock.CreateTimer(_ => startup.TrySetResult(false), null, ScreenFrameTimeout.Limit, Timeout.InfiniteTimeSpan))
            {
                bool ready = startup.Task.WaitAsync(token).GetAwaiter().GetResult();
                token.ThrowIfCancellationRequested();
                if (!ready) throw new TimeoutException("The selected X11 window produced no video frames.");
            }
            int status = pending.WaitAsync(token).GetAwaiter().GetResult();
            token.ThrowIfCancellationRequested();
            if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            if (status != 0) throw new IOException("X11 window closed or unavailable");
        }
        finally
        {
            // A blocked XCB call can retain Publish after cancellation or timeout. Only an
            // in-flight conversion needs to keep the resize buffer alive.
            Volatile.Write(ref converter, null);
            lock (gate) sink = null;
            wake.Set();
            _ = pending.ContinueWith(t => { _ = t.Exception; wake.Dispose(); }, TaskScheduler.Default);
        }
    }
}
#endif
