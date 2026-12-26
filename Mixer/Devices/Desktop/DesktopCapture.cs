using HaishinKit.Mixer.Screens;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using HaishinKit.Mixer.Video;

namespace HaishinKit.Mixer.Devices;

/// <summary>Optional application storage for single-use Wayland ScreenCast restore tokens.</summary>
/// <remarks>Called on capture workers. Implementations must be thread-safe and protect these opaque
/// tokens as private user data. Keep separate entries for "portal" and "portal:multiple".</remarks>
public interface IPortalRestoreStore
{
    /// <summary>Atomically takes and removes a previous token, or returns null for a fresh picker.</summary>
    string? Take(string id);
    /// <summary>Stores the replacement token issued by a successful portal session.</summary>
    void Save(string id, string token);
}

/// <summary>Linux desktop capture via X11 or a user-selected XDG ScreenCast stream.</summary>
public static class DesktopCapture
{
    internal static bool Wayland => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")) ||
        string.Equals(Environment.GetEnvironmentVariable("XDG_SESSION_TYPE"), "wayland", StringComparison.OrdinalIgnoreCase);

    /// <summary>Checks that the native module loads. The session may still lack a portal backend.</summary>
    public static bool IsAvailable => HasExport(Wayland ? "hk_screen_capture" : "hk_screen_x11");

    /// <summary>Whether this Wayland session has a bridge with multiple selection and token support.
    /// The desktop portal may still decline either capability.</summary>
    public static bool SupportsPortalRestore => Wayland && HasExport("hk_screen_capture_v2");

    /// <summary>Process-wide opt-in to persistent Wayland capture. Null by default for fresh selection.
    /// The factory supplies a store for each request, pairing Take and Save even for overlapping pickers.</summary>
    public static Func<IPortalRestoreStore>? PortalRestoreStore
    {
        get => Volatile.Read(ref store);
        set => Volatile.Write(ref store, value);
    }
    private static Func<IPortalRestoreStore>? store;

    private static bool HasExport(string name) => OperatingSystem.IsLinux() && CheckExport("hkscreen", name, required: false);

    private static bool CheckExport(string library, string symbol, bool required) =>
        NativeBridgeProbe.Inspect(library, typeof(DesktopCapture).Assembly, bridge =>
        {
            if (bridge.HasExports(symbol)) return true;
            if (!required) return false;
            if (!bridge.IsLoaded) throw new DllNotFoundException($"Screen discovery requires {library}.");
            throw new EntryPointNotFoundException($"The {library} bridge is missing {symbol}.");
        });

    /// <summary>Lists session choices without opening a display or requesting permission.</summary>
    public static IReadOnlyList<MediaDevice> ListDevices()
    {
        RequireLinux();
        if (Wayland)
        {
            var picker = new MediaDevice("portal", "Share screen or window (Wayland portal)", MediaDeviceKind.Screen);
            return SupportsPortalRestore
                ? [picker, new("portal:multiple", "Share multiple monitors (Wayland portal)", MediaDeviceKind.Screen)]
                : [picker];
        }
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")))
            return [new("x11", "Desktop (X11)", MediaDeviceKind.Screen)];
        return [];
    }

    internal static IReadOnlyList<MediaDevice> RefreshDevices()
    {
        CheckExport("hkscreen", Wayland ? "hk_screen_capture" : "hk_screen_x11", required: true);
        return ListDevices();
    }

    private const string DisplayPrefix = "x11:display:";

    /// <summary>Returns the active X11 logical monitors. Returns an empty list if the session,
    /// or optional desktop bridge lacks monitor discovery. Null means the RandR query
    /// failed or timed out. Keep any active selection until a successful refresh.</summary>
    public static async Task<IReadOnlyList<MediaDevice>?> TryListX11DisplaysAsync()
    {
        if (!X11WindowCapture.IsAvailable || !HasExport("hk_screen_x11_monitor")) return [];
        try { return await QueryX11DisplaysAsync().ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException or
            DllNotFoundException or EntryPointNotFoundException) { return null; }
    }

    internal static Task<IReadOnlyList<MediaDevice>> ListX11DisplaysAsync()
    {
        CheckExport("hkscreen", "hk_screen_x11_monitor", required: true);
        return QueryX11DisplaysAsync();
    }

    private static async Task<IReadOnlyList<MediaDevice>> QueryX11DisplaysAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            return await Task.Run(() =>
            {
                var (display, index) = Connect(timeout.Token, randr: true);
                using (display)
                {
                    var devices = new List<MediaDevice>();
                    void Found(nint text, int length, int width, int height)
                    {
                        var name = Marshal.PtrToStringUTF8(text, length);
                        if (string.IsNullOrWhiteSpace(name) || name.Contains('\0') || name.Contains('\uFFFD')) return;
                        devices.Add(new(DisplayPrefix + name, $"X11 · {name} · {width}×{height}", MediaDeviceKind.Screen));
                    }

                    var message = new byte[512];
                    int result = CaptureMonitor(display, index, 1, (_, _, _, _) => timeout.IsCancellationRequested ? 0 : 1,
                        null, Found, message, message.Length);
                    timeout.Token.ThrowIfCancellationRequested();
                    if (result != 0)
                    {
                        int end = Array.IndexOf(message, (byte)0);
                        string detail = System.Text.Encoding.UTF8.GetString(message, 0, end < 0 ? message.Length : end);
                        throw new IOException(string.IsNullOrWhiteSpace(detail) ? "Could not enumerate X11 displays." : detail);
                    }
                    return devices.ToArray();
                }
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException error) when (timeout.IsCancellationRequested)
        {
            throw new TimeoutException("X11 display discovery timed out.", error);
        }
    }

    /// <summary>Reads independently owned, opaque limited-range BT.601 NV12 frames on the calling
    /// worker thread. The requested rate is a maximum. An odd last row or column is cropped.</summary>
    public static void Read(string id, int frameRate, Action<ScreenFrame> receive, CancellationToken cancellation)
        => Read(id, null, frameRate, receive, cancellation);

    internal static void Read(string id, (int Width, int Height)? target, int frameRate,
        Action<ScreenFrame> receive, CancellationToken cancellation)
    {
        RequireLinux();
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(receive);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(frameRate);
        bool monitor = id.StartsWith(DisplayPrefix, StringComparison.Ordinal) && id.Length > DisplayPrefix.Length && !id.Contains('\0');
        if (!monitor && id is not ("x11" or "portal" or "portal:multiple"))
            throw new ArgumentException("Choose an X11 desktop, X11 display or Wayland picker.", nameof(id));
        cancellation.ThrowIfCancellationRequested();
        if ((id == "x11" || monitor) && Wayland)
            throw new InvalidOperationException("Use the screen sharing portal in a Wayland session.");

        ReadFrames(id, target, frameRate, receive, cancellation);
    }

    internal static IReadOnlyList<MediaDevice> ListMacDevices(bool required = false)
    {
        if (!OperatingSystem.IsMacOSVersionAtLeast(14))
        {
            if (required) throw new PlatformNotSupportedException("The system picker requires macOS 14.");
            return [];
        }
        if (!CheckExport("hkscreenmac", "hk_screen_mac", required)) return [];
        return [new("portal", "Share screen or window (ScreenCaptureKit)", MediaDeviceKind.Screen)];
    }

    [DllImport("hkscreenmac", EntryPoint = "hk_screen_mac")]
    private static extern int CaptureMac(int width, int height, int rate, FrameCallback callback,
        [Out] byte[] error, int capacity);

    [DllImport("hkscreenmac", EntryPoint = "hk_screen_mac_source")]
    private static extern int CaptureMacSource(int rate, FrameCallback callback, [Out] byte[] error, int capacity);

    internal static void ReadMac(string id, (int Width, int Height)? target, int rate, Action<ScreenFrame> receive, CancellationToken token)
    {
        if (id != "portal") throw new ArgumentException("Choose the macOS screen picker.", nameof(id));
        if (!OperatingSystem.IsMacOSVersionAtLeast(14)) throw new PlatformNotSupportedException("Requires macOS 14.");
        token.ThrowIfCancellationRequested();
        ReadFrames(id, target, rate, receive, token);
    }

    private static void ReadFrames(string id, (int Width, int Height)? target, int frameRate,
        Action<ScreenFrame> receive, CancellationToken cancellation)
    {
        ExceptionDispatchInfo? failure = null;
        long? started = null;
        bool received = false;
        // ScreenCaptureKit already scales at capture time.
        var converter = new FrameConverter(OperatingSystem.IsMacOS() ? null : target);
        var pacer = new FramePacer(frameRate, receive, converter);
        int OnFrame(nint data, int width, int height, int stride)
        {
            if (failure != null || cancellation.IsCancellationRequested) return 0;
            try
            {
                if (!received)
                {
                    // (null, -1, 0, 0) marks a successful stream start. Ordinary polls
                    // also happen during selection and are all that older bridges send.
                    if (data == 0 && width == -1) started ??= Stopwatch.GetTimestamp();
                    if (started is long start)
                        ScreenFrameTimeout.Check(Stopwatch.GetElapsedTime(start), "The selected screen produced no video frames.");
                }
                if (data != 0)
                {
                    converter.Update(data, width, height, stride);
                    received = true;
                }
                // Polls also deliver a pending final update when the desktop becomes static.
                pacer.Tick(Stopwatch.GetTimestamp());
            }
            catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
            return failure == null && !cancellation.IsCancellationRequested ? 1 : 0;
        }

        byte[] message = new byte[512];
        int result;
        if (id == "x11" || id.StartsWith(DisplayPrefix, StringComparison.Ordinal))
        {
            string? monitor = id == "x11" ? null : id[DisplayPrefix.Length..];
            if (monitor != null && !HasExport("hk_screen_x11_monitor"))
                throw new NotSupportedException("Rebuild the desktop capture bridge with xcb-randr.");
            var (display, index) = Connect(cancellation, randr: monitor != null);
            using (display)
            {
                cancellation.ThrowIfCancellationRequested();
                started = Stopwatch.GetTimestamp();
                result = monitor == null
                    ? CaptureX11(display, index, frameRate, OnFrame, message, message.Length)
                    : CaptureMonitor(display, index, frameRate, OnFrame, monitor, null, message, message.Length);
            }
        }
        else if (OperatingSystem.IsMacOS())
            result = target is { } size
                ? CaptureMac(size.Width, size.Height, frameRate, OnFrame, message, message.Length)
                : CaptureMacSource(frameRate, OnFrame, message, message.Length);
        else
        {
            bool multiple = id == "portal:multiple";
            var factory = PortalRestoreStore;
            if ((multiple || factory != null) && SupportsPortalRestore)
            {
                var current = factory?.Invoke();
                string? restore = current?.Take(id);
                if (string.IsNullOrEmpty(restore) || restore.Contains('\0')) restore = null;
                cancellation.ThrowIfCancellationRequested();

                void OnToken(nint value)
                {
                    if (failure != null || cancellation.IsCancellationRequested || factory != PortalRestoreStore) return;
                    try
                    {
                        if (Marshal.PtrToStringUTF8(value) is { Length: > 0 } token)
                            current!.Save(id, token);
                    }
                    catch (Exception ex) { failure = ExceptionDispatchInfo.Capture(ex); }
                }

                result = CapturePortal(multiple ? 1 : 0, frameRate, OnFrame, restore,
                    current == null ? null : OnToken, message, message.Length);
            }
            else if (multiple)
                throw new NotSupportedException("Multiple monitors require Wayland and the updated desktop capture bridge.");
            else
                result = Capture(1, frameRate, OnFrame, message, message.Length);
        }
        failure?.Throw();
        cancellation.ThrowIfCancellationRequested();
        if (result != 0) throw new IOException(System.Text.Encoding.UTF8.GetString(message).TrimEnd('\0'));
    }

    // XCB has no cancellation API for the initial setup exchange. Bound stalled handshakes
    // to one, without retaining the frame receiver or blocking session shutdown.
    private static readonly SemaphoreSlim opening = new(1, 1);
    private static (Display, int) Connect(CancellationToken token, bool randr)
    {
        var timeout = TimeSpan.FromSeconds(5);
        if (!opening.Wait(timeout, token)) throw new TimeoutException("An X11 connection is still pending.");
        Task<(Display, int)> pending;
        try
        {
            pending = Task.Factory.StartNew(() =>
            {
                try
                {
                    var display = xcb_connect(0, out int index);
                    try
                    {
                        if (randr && SupportsRandR(display) == 0) throw new IOException("X11 RandR 1.5 unavailable.");
                        return (display, index);
                    }
                    catch { display.Dispose(); throw; }
                }
                finally { opening.Release(); }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        catch { opening.Release(); throw; }

        try { return pending.WaitAsync(timeout, token).GetAwaiter().GetResult(); }
        catch
        {
            _ = pending.ContinueWith(static task =>
            {
                if (task.IsCompletedSuccessfully) task.Result.Item1.Dispose();
                else _ = task.Exception;
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw;
        }
    }

    private sealed class Display() : Microsoft.Win32.SafeHandles.SafeHandleZeroOrMinusOneIsInvalid(true)
    {
        protected override bool ReleaseHandle() { xcb_disconnect(handle); return true; }
    }

    [DllImport("libxcb.so.1")] private static extern Display xcb_connect(nint name, out int screen);
    [DllImport("libxcb.so.1")] private static extern void xcb_disconnect(nint display);
    [DllImport("hkscreen", EntryPoint = "hk_screen_x11")]
    private static extern int CaptureX11(Display display, int index, int rate, FrameCallback callback,
        [Out] byte[] error, int capacity);

    private delegate void DisplayFound(nint text, int length, int width, int height);
    [DllImport("hkscreen", EntryPoint = "hk_screen_x11_randr")]
    private static extern int SupportsRandR(Display display);
    [DllImport("hkscreen", EntryPoint = "hk_screen_x11_monitor")]
    private static extern int CaptureMonitor(Display display, int index, int rate, FrameCallback callback,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? name, DisplayFound? found, [Out] byte[] error, int capacity);

    private sealed class FramePacer(int rate, Action<ScreenFrame> receive, FrameConverter converter)
    {
        private long due;

        public void Tick(long now)
        {
            if (now < due || converter.TakeFrame() is not { } current) return;
            due = now + Stopwatch.Frequency / rate;
            receive(current);
        }
    }

    // One converter per capture worker. Only an undelivered update can be overwritten.
    internal sealed class FrameConverter((int Width, int Height)? target)
    {
        private byte[]? canvas;
        private CaptureRect previous;
        private (byte[] Pixels, int Width, int Height)? pending;

        public ScreenFrame ConvertFrame(nint data, int width, int height, int stride)
        {
            Update(data, width, height, stride);
            return TakeFrame()!;
        }

        public unsafe void Update(nint data, int width, int height, int stride)
        {
            width &= ~1;
            height &= ~1;
            if (width < 2 || height < 2 || stride < (long)width * 4)
                throw new ArgumentException("Invalid screen frame dimensions or stride.");
            var source = new ReadOnlySpan<byte>((void*)data, checked((height - 1) * stride + width * 4));
            if (target is { } size && size != (width, height))
            {
                var area = new CaptureRect(0, 0, width, height).Fit(size);
                if (canvas == null) canvas = new byte[checked(size.Width * size.Height * 4)];
                else if (area != previous) Array.Clear(canvas);
                previous = area;
                area.Draw(source, stride, (width, height), canvas, size.Width * 4);
                source = canvas;
                (width, height) = size;
                stride = width * 4;
            }
            int length = Nv12Size.ByteCount(width, height);
            var pixels = pending?.Pixels;
            if (pixels?.Length != length) pixels = GC.AllocateUninitializedArray<byte>(length);
            ScreenFrame.CopyOpaqueBgra32ToNv12(source, width, height, stride, pixels);
            pending = (pixels, width, height);
        }

        public ScreenFrame? TakeFrame()
        {
            if (pending is not { } frame) return null;
            // Transfer ownership before calling the receiver, even if it throws.
            pending = null;
            return new ScreenFrame(frame.Pixels, frame.Width, frame.Height) { Format = VideoLayerFormat.Nv12SrgbBt601 };
        }
    }

    private static void RequireLinux()
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Desktop capture requires Linux.");
    }

    private delegate int FrameCallback(nint data, int width, int height, int stride);
    private delegate void TokenCallback(nint token);
    [DllImport("hkscreen", EntryPoint = "hk_screen_capture_v2")]
    private static extern int CapturePortal(int multiple, int rate, FrameCallback callback,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? restore, TokenCallback? onToken, [Out] byte[] error, int capacity);
    [DllImport("hkscreen", EntryPoint = "hk_screen_capture")]
    private static extern int Capture(int portal, int rate, FrameCallback callback, [Out] byte[] error, int capacity);
}
