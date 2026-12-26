#if WINDOWS
using System.Diagnostics;
using System.Runtime.InteropServices;
using static HaishinKit.Interop.Windows.ComInterop;
using static HaishinKit.Mixer.Devices.WindowsGraphicsCapture.WgcInterop;
using HaishinKit.Mixer.Video;
using HaishinKit.Mixer.Screens;

namespace HaishinKit.Mixer.Devices.WindowsGraphicsCapture;

internal static class WindowsScreenCapture
{
    private static bool Japanese => System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ja";
    internal static MediaDevice Device => new("win:desktop", Japanese ? "画面全体（すべてのモニター）" : "Desktop (all monitors)", MediaDeviceKind.Screen);
    internal static IReadOnlyList<MediaDevice> ListDisplays(bool refreshing = false)
    {
        Monitor[] layout;
        try { layout = ListMonitors(); }
        catch (IOException) when (!refreshing) { return []; } // A remote session may still have shareable windows.
        if (refreshing && layout.Any(m => m.Name.Length == 0))
            throw new IOException("Could not identify all displays.");
        return layout.Where(m => m.Name.Length > 0).OrderBy(m => m.Name, StringComparer.Ordinal).Select(m =>
        {
            string label = m.Name.StartsWith(@"\\.\DISPLAY", StringComparison.Ordinal)
                ? (Japanese ? "ディスプレイ " : "Display ") + m.Name[11..] : m.Name;
            return new MediaDevice(m.Id, $"{label} · {m.Rect.Right - m.Rect.Left}×{m.Rect.Bottom - m.Rect.Top}", MediaDeviceKind.Screen);
        }).ToArray();
    }

    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<MediaDevice, WindowSource> windows = new();
    internal static bool SameWindow(MediaDevice left, MediaDevice right) =>
        windows.TryGetValue(left, out var a) && windows.TryGetValue(right, out var b) &&
        a.Handle == b.Handle && a.ProcessId == b.ProcessId;

    internal static IEnumerable<MediaDevice> ListWindows(bool refreshing = false)
    {
        // Titles can change during capture. Use the same identity as Validate and
        // keep IDs scoped to live objects in this process.
        var known = windows.ToLookup(entry => (entry.Value.Handle, entry.Value.ProcessId), entry => entry.Key);
        foreach (var window in EnumerateWindows(refreshing))
        {
            var matches = known[(window.Handle, window.ProcessId)];
            string name = (Japanese ? "ウィンドウ · " : "Window · ") + window.Title;
            if (matches.FirstOrDefault(device => device.Name == name) is { } existing)
            {
                yield return existing;
                continue;
            }
            var item = new MediaDevice(matches.FirstOrDefault()?.Id ?? $"window:{Guid.NewGuid():N}", name, MediaDeviceKind.Screen);
            windows.Add(item, window);
            yield return item;
        }
    }

    internal static void Read(MediaDevice device, (int Width, int Height)? target, int frameRate,
        Action<ScreenFrame> receive, CancellationToken token)
    {
        bool single = device.Id.StartsWith("win:display:", StringComparison.Ordinal);
        if (!windows.TryGetValue(device, out var window) && device.Id != Device.Id && !single)
            throw new ArgumentException("Select a current screen or window.", nameof(device));
        if (!Supported()) throw new PlatformNotSupportedException("Windows Graphics Capture requires Windows 10 1903 or later and capture support.");
        Check(RoInitialize(1));
        try
        {
            using var gpu = new CaptureDevice11();
            var sources = new List<WgcSource>();
            var wait = new WgcFrameWait(TimeProvider.System, token);
            Size? requested = target is { } dimensions ? new Size(dimensions.Width, dimensions.Height) : null;
            Monitor[] monitors = [];
            try
            {
                if (window != null)
                {
                    Validate(window);
                    sources.Add(new(gpu, wait, window.Handle, requested, null));
                }
                else OpenDesktop(SelectedLayout());

                var canvas = sources[0].Canvas;
                var bgra = new byte[checked(canvas.Width * canvas.Height * 4)];
                var interval = TimeSpan.FromSeconds(1d / frameRate);
                long checkedLayout = Stopwatch.GetTimestamp();
                while (!token.IsCancellationRequested)
                {
                    long start = Stopwatch.GetTimestamp();
                    if (window != null) Validate(window);
                    else if (Stopwatch.GetElapsedTime(checkedLayout) >= TimeSpan.FromSeconds(1))
                    {
                        var layout = SelectedLayout();
                        if (!monitors.SequenceEqual(layout))
                            ResetDesktop(layout);
                        checkedLayout = start;
                    }
                    bool changed = false;
                    foreach (var source in sources)
                    {
                        changed |= source.Update(bgra);
                        if (source.MonitorChanged) break;
                    }
                    if (sources.Exists(source => source.MonitorChanged))
                    {
                        // WGC can receive the mode change before EnumDisplayMonitors does.
                        var layout = SelectedLayout();
                        for (int retry = 0; requested == null && monitors.SequenceEqual(layout) && retry < 20; retry++)
                        {
                            if (token.WaitHandle.WaitOne(50)) return;
                            wait.Check();
                            layout = SelectedLayout();
                        }
                        if (monitors.SequenceEqual(layout))
                            throw new IOException("The shared display closed or changed size. Reconnect screen sharing.");
                        ResetDesktop(layout);
                    }
                    // WGC drops the resize notification frame before recreating its pool.
                    // Replace the entire output before copying any pixels at the new size.
                    if (canvas != sources[0].Canvas)
                    {
                        canvas = sources[0].Canvas;
                        bgra = new byte[checked(canvas.Width * canvas.Height * 4)];
                    }
                    if (changed && sources.TrueForAll(source => source.Ready))
                    {
                        wait.Complete();
                        var (width, height) = canvas;
                        var pixels = GC.AllocateUninitializedArray<byte>(width * height * 3 / 2);
                        ScreenFrame.CopyOpaqueBgra32ToNv12(bgra, width, height, width * 4, pixels);
                        if (!token.IsCancellationRequested)
                            receive(new ScreenFrame(pixels, width, height) { Format = VideoLayerFormat.Nv12SrgbBt601 });
                    }
                    var delay = interval - Stopwatch.GetElapsedTime(start);
                    if (delay > TimeSpan.Zero && token.WaitHandle.WaitOne(delay)) break;
                }

                Monitor[] SelectedLayout()
                {
                    var layout = ListMonitors();
                    if (!single) return layout;
                    foreach (var monitor in layout)
                        if (monitor.Name.Length > 0 && monitor.Id == device.Id) return [monitor];
                    throw new IOException("The selected display is no longer available.");
                }

                void ResetDesktop(Monitor[] layout)
                {
                    if (requested != null) throw new IOException("Display layout changed. Reconnect screen sharing.");
                    foreach (var source in sources) source.Dispose();
                    sources.Clear();
                    OpenDesktop(layout);
                    canvas = sources[0].Canvas;
                    bgra = new byte[checked(canvas.Width * canvas.Height * 4)];
                }

                void OpenDesktop(Monitor[] layout)
                {
                    monitors = layout;
                    var bounds = new CaptureRect(monitors.Min(m => m.Rect.Left), monitors.Min(m => m.Rect.Top),
                        monitors.Max(m => m.Rect.Right), monitors.Max(m => m.Rect.Bottom));
                    var canvas = requested ?? SourceSize(checked(bounds.Right - bounds.Left), checked(bounds.Bottom - bounds.Top));
                    var output = bounds.Fit((canvas.Width, canvas.Height));
                    foreach (var monitor in monitors)
                    {
                        wait.Check();
                        sources.Add(new(gpu, wait, monitor.Handle, canvas, monitor.Rect.Project(bounds, output)));
                    }
                }
            }
            finally { foreach (var source in sources) source.Dispose(); }
        }
        finally { RoUninitialize(); }
    }

    internal static Size SourceSize(int width, int height)
    {
        double scale = Math.Min(1, 8192d / Math.Max(width, height));
        return new(Math.Max(2, (int)(width * scale) & ~1), Math.Max(2, (int)(height * scale) & ~1));
    }

    private static void Validate(WindowSource source)
    {
        GetWindowThreadProcessId(source.Handle, out uint owner);
        if (owner != source.ProcessId || !IsWindowVisible(source.Handle) || IsIconic(source.Handle))
            throw new IOException("The captured window is closed or minimized.", unchecked((int)0x80070578));
    }

    private readonly record struct Monitor(nint Handle, CaptureRect Rect, string Name)
    {
        // A display number can be reassigned on disconnect. Scope selections to the current handle.
        internal string Id => $"win:display:{Name}:{Handle:X}";
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfo
    {
        public int Size;
        public CaptureRect Monitor;
        public CaptureRect Work;
        public int Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
    }

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    private static extern bool GetMonitorInfo(nint handle, ref MonitorInfo info);

    private static Monitor[] ListMonitors()
    {
        var monitors = new List<Monitor>();
        nint previous = SetThreadDpiAwarenessContext(-4); // PER_MONITOR_AWARE_V2
        try
        {
            if (!EnumDisplayMonitors(0, 0, (nint handle, nint _, ref CaptureRect rect, nint _) =>
            {
                if (rect.Right > rect.Left && rect.Bottom > rect.Top)
                {
                    var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>(), Device = "" };
                    monitors.Add(new(handle, rect, GetMonitorInfo(handle, ref info) ? info.Device : ""));
                }
                return true;
            }, 0) || monitors.Count == 0) throw new IOException("No display available for capture.");
            return monitors.OrderBy(m => m.Handle).ToArray();
        }
        finally { if (previous != 0) SetThreadDpiAwarenessContext(previous); }
    }

    private delegate bool EnumerateMonitor(nint monitor, nint dc, ref CaptureRect rect, nint data);
    [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(nint dc, nint clip, EnumerateMonitor callback, nint data);
    [DllImport("user32.dll")] private static extern nint SetThreadDpiAwarenessContext(nint context);
    private delegate bool EnumerateWindow(nint window, nint data);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumerateWindow callback, nint data);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(nint window, int index);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint window, int attribute, out int value, int size);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint window);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint processId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextLength(nint window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(nint window, System.Text.StringBuilder text, int count);

    internal sealed record WindowSource(nint Handle, uint ProcessId, string Title);

    private static IReadOnlyList<WindowSource> EnumerateWindows(bool refreshing)
    {
        var windows = new List<WindowSource>();
        bool listed = EnumWindows((handle, _) =>
        {
            // A same-process title query sends a synchronous message to the UI.
            GetWindowThreadProcessId(handle, out uint processId);
            if (processId == 0 || processId == Environment.ProcessId)
                return true;
            if (!IsWindowVisible(handle) || IsIconic(handle) || GetWindowTextLength(handle) <= 0 ||
                (GetWindowLong(handle, -20) & 0x80) != 0 || // WS_EX_TOOLWINDOW
                (DwmGetWindowAttribute(handle, 14, out int cloaked, sizeof(int)) == 0 && cloaked != 0))
                return true;
            var name = new System.Text.StringBuilder(1024);
            if (GetWindowText(handle, name, name.Capacity) > 0)
                windows.Add(new WindowSource(handle, processId, name.ToString()));
            return true;
        }, 0);
        if (refreshing && !listed) throw new IOException("Could not refresh the window list.");
        return windows.OrderBy(item => item.Title, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }
}
#endif
