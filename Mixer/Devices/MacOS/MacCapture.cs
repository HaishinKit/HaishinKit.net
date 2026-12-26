using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using HaishinKit.Mixer.Video;
using HaishinKit.Mixer.Screens;
using Microsoft.Win32.SafeHandles;

namespace HaishinKit.Mixer.Devices;

// Platform adapter; callers own the capture worker and receive independently owned frames.
internal static class MacCapture
{
    private const string Library = "hkmaccapture";
    internal const string WindowPrefix = "mac-screen:window:";
    // The private open ID includes the owning PID. Only discovery objects carry it.
    private static readonly ConditionalWeakTable<MediaDevice, string> windows = new();

    internal static bool SameWindow(MediaDevice left, MediaDevice right) =>
        windows.TryGetValue(left, out var a) && windows.TryGetValue(right, out var b) && a == b;

    private static (bool Loaded, bool CanOpen, bool CanFreeString) ProbeBridge() =>
        NativeBridgeProbe.Inspect(Library, typeof(MacCapture).Assembly,
            static bridge => (bridge.IsLoaded, bridge.HasExports("hk_capture_open"), bridge.HasExports("hk_capture_free_string")));

    internal static bool IsAvailable => OperatingSystem.IsMacOS() && ProbeBridge().CanOpen;

    internal static IReadOnlyList<MediaDevice> ListDevices() =>
        OperatingSystem.IsMacOS() && ProbeBridge() is { CanOpen: true, CanFreeString: true } ? ReadDevices(ListNative()) : [];

    private static bool CanList(bool required)
    {
        var bridge = ProbeBridge();
        if (!required && !bridge.CanOpen) return false;
        if (!bridge.Loaded) throw new DllNotFoundException("Capture discovery requires libhkmaccapture.dylib.");
        if (!bridge.CanOpen) throw new EntryPointNotFoundException("The capture bridge is missing hk_capture_open.");
        // Every list function allocates a string. Verify the release path first.
        if (!bridge.CanFreeString) throw new EntryPointNotFoundException("The capture bridge is missing hk_capture_free_string.");
        return true;
    }

    internal static IEnumerable<MediaDevice> ListCameras()
    {
        CanList(required: true);
        nint data;
        try { data = ListCamerasNative(); }
        catch (EntryPointNotFoundException) { data = ListNative(); } // Older bridges combine cameras and screens.
        if (data == 0) throw new IOException("Could not enumerate macOS cameras.");
        return ReadDevices(data).Where(device => device.Kind == MediaDeviceKind.Camera);
    }

    internal static int CameraAuthorization => CameraAuthorizationNative();

    internal static IReadOnlyList<MediaDevice> RefreshScreens(bool required = false)
    {
        if (!CanList(required)) return [];
        nint data = RefreshScreensNative();
        if (data == 0) throw new IOException("Could not refresh the macOS screen list.");
        return ReadDevices(data).Where(device => device.Kind == MediaDeviceKind.Screen).ToArray();
    }

    private static IReadOnlyList<MediaDevice> ReadDevices(nint data)
    {
        if (data == 0) return [];
        try
        {
            using var json = JsonDocument.Parse(Marshal.PtrToStringUTF8(data)!);
            return json.RootElement.EnumerateArray().Select(ReadDevice).ToArray();
        }
        finally { FreeStringNative(data); }
    }

    private static MediaDevice ReadDevice(JsonElement value)
    {
        var device = new MediaDevice(value.GetProperty("id").GetString()!, value.GetProperty("name").GetString()!,
            value.GetProperty("kind").GetString() == "camera" ? MediaDeviceKind.Camera : MediaDeviceKind.Screen);
        if (device.Kind == MediaDeviceKind.Screen && device.Id.StartsWith(WindowPrefix, StringComparison.Ordinal) &&
            value.TryGetProperty("ownerPid", out var owner) && owner.ValueKind == JsonValueKind.Number &&
            owner.TryGetInt32(out int pid) && pid > 0)
            windows.Add(device, FormattableString.Invariant($"window:{device.Id[WindowPrefix.Length..]}:{pid}"));
        return device;
    }

    // Explicit actions, or a selected capture input, may request consent. Enumeration never does.
    internal static bool RequestCameraAccess(CancellationToken cancellation = default)
    {
        RequireMac();
        cancellation.ThrowIfCancellationRequested();
        int result = RequestCameraNative();
        if (result < 0) Check(result);
        var clock = Stopwatch.StartNew();
        while (CameraAuthorizationNative() == 0)
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(60)) throw new TimeoutException("Camera permission is awaiting a response.");
            if (cancellation.WaitHandle.WaitOne(50)) cancellation.ThrowIfCancellationRequested();
        }
        return CameraAuthorizationNative() == 3;
    }

    internal static bool RequestScreenAccess()
    {
        RequireMac();
        return ScreenAuthorizedNative() != 0 || RequestScreenNative() != 0;
    }

    internal static bool CameraAccessGranted => IsAvailable && CameraAuthorizationNative() == 3;
    internal static bool ScreenAccessGranted => IsAvailable && ScreenAuthorizedNative() != 0;

    internal static void ReadCamera(string id, int width, int height, int fps, Action<ScreenFrame> receive, CancellationToken cancellation)
    {
        Validate(id, "mac-camera:", fps, receive, cancellation);
        Nv12Size.ByteCount(width, height);
        if (width > 8192 || height > 8192) throw new ArgumentOutOfRangeException(nameof(width));
        if (!CameraAccessGranted && !RequestCameraAccess(cancellation))
            throw new UnauthorizedAccessException("Allow camera access for this application in macOS System Settings > Privacy & Security > Camera.");
        Read(0, id["mac-camera:".Length..], width, height, fps, receive, cancellation, TimeProvider.System);
    }

    internal static void ReadScreen(MediaDevice device, int fps, Action<ScreenFrame> receive, CancellationToken cancellation) =>
        ReadSelectedScreen(1, device, 2, 2, fps, receive, cancellation);

    internal static void ReadScreen(MediaDevice device, int width, int height, int fps, Action<ScreenFrame> receive, CancellationToken cancellation)
    {
        Nv12Size.ByteCount(width, height);
        if (width > 8192 || height > 8192) throw new ArgumentOutOfRangeException(nameof(width));
        ReadSelectedScreen(2, device, width, height, fps, receive, cancellation);
    }

    private static string ScreenId(MediaDevice device)
    {
        if (!device.Id.StartsWith(WindowPrefix, StringComparison.Ordinal)) return device.Id["mac-screen:".Length..];
        if (windows.TryGetValue(device, out var id)) return id;
        throw new ArgumentException("Window owner unknown. Use the original discovery object. If needed, rebuild libhkmaccapture.dylib and select the window again.", nameof(device));
    }

    private static void ReadSelectedScreen(int mode, MediaDevice device, int width, int height, int fps,
        Action<ScreenFrame> receive, CancellationToken cancellation)
    {
        Validate(device.Id, "mac-screen:", fps, receive, cancellation);
        string id = ScreenId(device);
        if (!ScreenAccessGranted && !RequestScreenAccess())
            throw new UnauthorizedAccessException("Allow screen recording for this application in macOS System Settings > Privacy & Security > Screen & System Audio Recording, then restart if requested.");
        Read(mode, id, width, height, fps, receive, cancellation, TimeProvider.System);
    }

    private static void Validate(string id, string prefix, int fps, Action<ScreenFrame> receive, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(receive);
        ArgumentOutOfRangeException.ThrowIfLessThan(fps, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(fps, 120);
        if (id == null || !id.StartsWith(prefix, StringComparison.Ordinal) || id.Length == prefix.Length || id.Contains('\0'))
            throw new ArgumentException("Choose a macOS capture endpoint from MediaDevices.ListDevices().", nameof(id));
        token.ThrowIfCancellationRequested();
        RequireMac();
    }

    private static void RequireMac()
    {
        if (!IsAvailable) throw new PlatformNotSupportedException("macOS capture requires libhkmaccapture.dylib.");
    }

    private static void Read(int mode, string id, int width, int height, int fps, Action<ScreenFrame> receive,
        CancellationToken token, TimeProvider clock)
    {
        Check(OpenNative(mode, id, width, height, fps, out nint raw));
        using var capture = new CaptureHandle(raw);
        if (capture.IsInvalid) throw new IOException("Unable to initialize macOS capture.");
        long started = clock.GetTimestamp();
        bool received = false;
        while (!token.IsCancellationRequested)
        {
            int result = NextNative(capture, out nint data, out int w, out int h, out int fullRange, out int bt709);
            if (result == 1)
            {
                byte[] pixels;
                try
                {
                    // A native read can cross the deadline even when it returns a frame.
                    token.ThrowIfCancellationRequested();
                    CheckFrameTimeout(mode, received, clock.GetElapsedTime(started));
                    if (w is < 2 or > 8192 || h is < 2 or > 8192 || ((w | h) & 1) != 0 || data == 0)
                        throw new InvalidDataException("Invalid macOS NV12 capture frame.");
                    pixels = new byte[Nv12Size.ByteCount(w, h)];
                    Marshal.Copy(data, pixels, 0, pixels.Length);
                }
                finally { if (data != 0) FreeFrameNative(data); }
                Nv12Color.ToLimitedBt601(pixels, w, w * h, fullRange != 0, bt709 != 0);
                token.ThrowIfCancellationRequested();
                receive(new ScreenFrame(pixels, w, h));
                received = true;
                started = clock.GetTimestamp();
            }
            else
            {
                // A pending read may report a disconnect as the session stops.
                token.ThrowIfCancellationRequested();
                Check(result);
                CheckFrameTimeout(mode, received, clock.GetElapsedTime(started));
            }
            token.WaitHandle.WaitOne(10);
        }
        token.ThrowIfCancellationRequested();
    }

    // Cameras must continue delivering frames; idle ScreenCaptureKit sources can legitimately stop.
    private static void CheckFrameTimeout(int mode, bool received, TimeSpan sinceFrame)
    {
        if (mode == 0) CameraFrameTimeout.Check(received, sinceFrame);
        else if (!received)
            ScreenFrameTimeout.Check(sinceFrame, "The selected macOS source produced no video frames. Check device availability and camera/screen recording permissions.");
    }

    private static void Check(int result)
    {
        if (result == 0) return;
        throw result switch
        {
            -2 => new UnauthorizedAccessException("macOS camera or screen recording permission is required."),
            -3 => new IOException("The selected camera, display or window is no longer available."),
            -4 => new NotSupportedException("Capture requires bounded even SDR NV12 with a BT.601 or BT.709 color matrix."),
            -5 => new TimeoutException("macOS screen capture timed out during setup or while waiting for a complete desktop frame."),
            -7 => new InvalidOperationException("The host application must provide NSCameraUsageDescription before requesting camera permission."),
            -6 => new IOException("The selected camera is suspended by macOS or its hardware privacy control. Make the camera available before selecting it again."),
            _ => new IOException($"macOS capture failed ({result}).")
        };
    }

    private sealed class CaptureHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        internal CaptureHandle(nint native) : base(true) => SetHandle(native);
        protected override bool ReleaseHandle() { CloseNative(handle); return true; }
    }

    [DllImport(Library, EntryPoint = "hk_capture_refresh_screens")] private static extern nint RefreshScreensNative();
    [DllImport(Library, EntryPoint = "hk_capture_list")] private static extern nint ListNative();
    [DllImport(Library, EntryPoint = "hk_capture_list_cameras")] private static extern nint ListCamerasNative();
    [DllImport(Library, EntryPoint = "hk_capture_free_string")] private static extern void FreeStringNative(nint data);
    [DllImport(Library, EntryPoint = "hk_capture_open")] private static extern int OpenNative(int mode, [MarshalAs(UnmanagedType.LPUTF8Str)] string id, int width, int height, int fps, out nint handle);
    [DllImport(Library, EntryPoint = "hk_capture_next")] private static extern int NextNative(CaptureHandle handle, out nint data, out int width, out int height, out int fullRange, out int bt709);
    [DllImport(Library, EntryPoint = "hk_capture_free_frame")] private static extern void FreeFrameNative(nint data);
    [DllImport(Library, EntryPoint = "hk_capture_close")] private static extern void CloseNative(nint handle);
    [DllImport(Library, EntryPoint = "hk_capture_camera_authorization")] private static extern int CameraAuthorizationNative();
    [DllImport(Library, EntryPoint = "hk_capture_request_camera_access")] private static extern int RequestCameraNative();
    [DllImport(Library, EntryPoint = "hk_capture_screen_authorized")] private static extern int ScreenAuthorizedNative();
    [DllImport(Library, EntryPoint = "hk_capture_request_screen_access")] private static extern int RequestScreenNative();
}
