using System.Diagnostics;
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

    internal static bool IsAvailable
    {
        get
        {
            if (!OperatingSystem.IsMacOS() || !NativeLibrary.TryLoad(Library, typeof(MacCapture).Assembly, null, out nint library)) return false;
            try { return NativeLibrary.TryGetExport(library, "hk_capture_open", out _); }
            finally { NativeLibrary.Free(library); }
        }
    }

    internal static IReadOnlyList<MediaDevice> ListDevices() => IsAvailable ? ReadDevices(ListNative()) : [];

    internal static IReadOnlyList<MediaDevice> RefreshScreens()
    {
        if (!IsAvailable) return [];
        nint data = RefreshScreensNative();
        if (data == 0) throw new IOException("Could not refresh the macOS screen list.");
        return ReadDevices(data);
    }

    private static IReadOnlyList<MediaDevice> ReadDevices(nint data)
    {
        if (data == 0) return [];
        try
        {
            using var json = JsonDocument.Parse(Marshal.PtrToStringUTF8(data)!);
            return json.RootElement.EnumerateArray().Select(value => new MediaDevice(
                value.GetProperty("id").GetString()!, value.GetProperty("name").GetString()!,
                value.GetProperty("kind").GetString() == "camera" ? MediaDeviceKind.Camera : MediaDeviceKind.Screen)).ToArray();
        }
        finally { FreeStringNative(data); }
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
        Read(0, id["mac-camera:".Length..], width, height, fps, receive, cancellation);
    }

    internal static void ReadScreen(string id, int fps, Action<ScreenFrame> receive, CancellationToken cancellation) =>
        ReadSelectedScreen(1, id, 2, 2, fps, receive, cancellation);

    internal static void ReadScreen(string id, int width, int height, int fps, Action<ScreenFrame> receive, CancellationToken cancellation)
    {
        Nv12Size.ByteCount(width, height);
        if (width > 8192 || height > 8192) throw new ArgumentOutOfRangeException(nameof(width));
        ReadSelectedScreen(2, id, width, height, fps, receive, cancellation);
    }

    private static void ReadSelectedScreen(int mode, string id, int width, int height, int fps,
        Action<ScreenFrame> receive, CancellationToken cancellation)
    {
        Validate(id, "mac-screen:", fps, receive, cancellation);
        if (!ScreenAccessGranted && !RequestScreenAccess())
            throw new UnauthorizedAccessException("Allow screen recording for this application in macOS System Settings > Privacy & Security > Screen & System Audio Recording, then restart if requested.");
        Read(mode, id["mac-screen:".Length..], width, height, fps, receive, cancellation);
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

    private static void Read(int mode, string id, int width, int height, int fps, Action<ScreenFrame> receive, CancellationToken token)
    {
        Check(OpenNative(mode, id, width, height, fps, out nint raw));
        using var capture = new CaptureHandle(raw);
        if (capture.IsInvalid) throw new IOException("Unable to initialize macOS capture.");
        var sinceFrame = Stopwatch.StartNew();
        bool received = false;
        while (!token.IsCancellationRequested)
        {
            int result = NextNative(capture, out nint data, out int w, out int h, out int fullRange, out int bt709);
            if (result != 0)
            {
                if (result != 1) { Check(result); throw new IOException("Unexpected capture output."); }
                byte[] pixels;
                try
                {
                    if (w is < 2 or > 8192 || h is < 2 or > 8192 || ((w | h) & 1) != 0 || data == 0)
                        throw new InvalidDataException("Invalid macOS NV12 capture frame.");
                    pixels = new byte[Nv12Size.ByteCount(w, h)];
                    Marshal.Copy(data, pixels, 0, pixels.Length);
                }
                finally { if (data != 0) FreeFrameNative(data); }
                Nv12Color.ToLimitedBt601(pixels, w, w * h, fullRange != 0, bt709 != 0);
                received = true;
                sinceFrame.Restart();
                receive(new ScreenFrame(pixels, w, h));
            }
            else CheckFrameTimeout(mode, received, sinceFrame.Elapsed);
            token.WaitHandle.WaitOne(10);
        }
        token.ThrowIfCancellationRequested();
    }

    // Cameras must continue delivering frames; idle ScreenCaptureKit sources can legitimately stop.
    private static void CheckFrameTimeout(int mode, bool received, TimeSpan sinceFrame)
    {
        if (!received && sinceFrame > TimeSpan.FromSeconds(10))
            throw new TimeoutException("The selected macOS source produced no video frames. Check device availability and camera/screen recording permissions.");
        if (mode == 0 && received && sinceFrame > TimeSpan.FromSeconds(5))
            throw new TimeoutException("The selected macOS camera stopped producing video frames. Check whether it was disconnected, suspended or blocked by a hardware privacy control, then select it again.");
    }

    private static void Check(int result)
    {
        if (result == 0) return;
        throw result switch
        {
            -2 => new UnauthorizedAccessException("macOS camera or screen recording permission is required."),
            -3 => new IOException("The selected camera, display or window is no longer available."),
            -4 => new NotSupportedException("Capture requires bounded even SDR NV12 with a BT.601 or BT.709 color matrix."),
            -5 => new TimeoutException("macOS screen capture did not complete setup in time."),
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
