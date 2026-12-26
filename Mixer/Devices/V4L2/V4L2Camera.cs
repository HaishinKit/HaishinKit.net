using HaishinKit.Mixer.Screens;
using System.ComponentModel;
using System.Runtime.InteropServices;
using HaishinKit.Mixer.Video;
using Microsoft.Win32.SafeHandles;

namespace HaishinKit.Mixer.Devices;

/// <summary>Single-planar V4L2 streaming capture on Linux. Supports NV12, YUYV, UYVY and optional MJPEG.</summary>
public static class V4L2Camera
{
    private const string Library = "hkv4l2";

    /// <summary>Lists accessible capture nodes without starting a video stream.</summary>
    public static IReadOnlyList<MediaDevice> ListDevices()
    {
        RequireLinux();
        return V4L2Devices.Linux.ListCameras();
    }

    /// <summary>Reads independently owned limited-range NV12 frames on the calling thread.</summary>
    /// <remarks>Use a dedicated worker. Size and rate are requests. The driver may choose a different
    /// mode, so use each frame's dimensions. Cancel and wait for this call to end before reopening
    /// the device. The callback runs synchronously after returning the native buffer to the driver.</remarks>
    /// <exception cref="TimeoutException">No frame arrived within ten seconds after opening
    /// the camera or five seconds after the previous callback returned.</exception>
    public static void Read(string id, int width, int height, int frameRate, Action<ScreenFrame> receive,
        CancellationToken cancellation)
    {
        RequireLinux();
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(receive);
        if (!V4L2Devices.IsDevicePath(id)) throw new ArgumentException("Expected a /dev/videoN device.", nameof(id));
        if (width is < 2 or > 8192 || (width & 1) != 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (height is < 2 or > 8192 || (height & 1) != 0) throw new ArgumentOutOfRangeException(nameof(height));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(frameRate);
        cancellation.ThrowIfCancellationRequested();

        int result = Open(id, ref width, ref height, frameRate, out int bt709, out CameraHandle handle);
        using (handle)
        {
            if (result < 0) throw Failure("open", id, result);
            ReadFrames(id, width, height, bt709 != 0, pixels => ReadFrame(handle, pixels, pixels.Length),
                receive, cancellation, TimeProvider.System);
        }
    }

    private static void ReadFrames(string id, int width, int height, bool bt709, Func<byte[], int> read,
        Action<ScreenFrame> receive, CancellationToken cancellation, TimeProvider clock)
    {
        int length = Nv12Size.ByteCount(width, height);
        long started = clock.GetTimestamp();
        bool received = false;
        while (true)
        {
            byte[] pixels = GC.AllocateUninitializedArray<byte>(length);
            int result;
            do
            {
                cancellation.ThrowIfCancellationRequested();
                result = read(pixels);
                cancellation.ThrowIfCancellationRequested();
                if (result < 0) throw Failure("read", id, result);
                CameraFrameTimeout.Check(received, clock.GetElapsedTime(started));
            } while (result == 0);
            if (bt709) Nv12Color.ToLimitedBt601(pixels, width, width * height, false, true);
            cancellation.ThrowIfCancellationRequested();
            receive(new ScreenFrame(pixels, width, height));
            received = true;
            started = clock.GetTimestamp();
        }
    }

    private static IOException Failure(string operation, string path, int result) =>
        new($"V4L2 {operation} failed for {path}: {new Win32Exception(-result).Message} (errno {-result}).");

    private static void RequireLinux()
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("V4L2 requires Linux.");
    }

    private sealed class CameraHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public CameraHandle() : base(true) { }
        protected override bool ReleaseHandle()
        {
            V4L2Camera.Close(handle);
            return true;
        }
    }

    [DllImport(Library, EntryPoint = "hk_v4l2_open")]
    private static extern int Open(string path, ref int width, ref int height, int fps, out int bt709, out CameraHandle handle);

    [DllImport(Library, EntryPoint = "hk_v4l2_read")]
    private static extern int ReadFrame(CameraHandle handle, [Out] byte[] pixels, int capacity);

    [DllImport(Library, EntryPoint = "hk_v4l2_close")]
    private static extern void Close(nint handle);
}
