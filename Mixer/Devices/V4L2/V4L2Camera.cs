using HaishinKit.Mixer.Screens;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using HaishinKit.Mixer.Video;
using Microsoft.Win32.SafeHandles;

namespace HaishinKit.Mixer.Devices;

/// <summary>Single-planar V4L2 streaming capture on Linux. Supports NV12, YUYV, UYVY and optional MJPEG.</summary>
public static class V4L2Camera
{
    private const string Library = "hkv4l2";
    private const string Prefix = "/dev/video";

    /// <summary>Lists accessible capture nodes without starting a video stream.</summary>
    public static IReadOnlyList<MediaDevice> ListDevices()
    {
        RequireLinux();
        var devices = new List<MediaDevice>();
        var card = new byte[33];
        foreach (string path in Directory.EnumerateFiles("/dev", "video*").Order(StringComparer.Ordinal))
        {
            if (!IsDevicePath(path) || Probe(path, card, card.Length) < 0)
                continue;
            string name = Encoding.UTF8.GetString(card, 0, Array.IndexOf(card, (byte)0)).Trim();
            devices.Add(new MediaDevice(path, name.Length == 0 ? path : name, MediaDeviceKind.Camera));
        }
        return devices;
    }

    /// <summary>Reads independently owned limited-range NV12 frames on the calling thread.</summary>
    /// <remarks>Use a dedicated worker. Size and rate are requests. The driver may choose a different
    /// mode, so use each frame's dimensions. Cancel and wait for this call to end before reopening
    /// the device. The callback runs synchronously after returning the native buffer to the driver.</remarks>
    public static void Read(string id, int width, int height, int frameRate, Action<ScreenFrame> receive,
        CancellationToken cancellation)
    {
        RequireLinux();
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(receive);
        if (!IsDevicePath(id)) throw new ArgumentException("Expected a /dev/videoN device.", nameof(id));
        if (width is < 2 or > 8192 || (width & 1) != 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (height is < 2 or > 8192 || (height & 1) != 0) throw new ArgumentOutOfRangeException(nameof(height));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(frameRate);
        cancellation.ThrowIfCancellationRequested();

        int result = Open(id, ref width, ref height, frameRate, out int bt709, out CameraHandle handle);
        using (handle)
        {
            if (result < 0) throw Failure("open", id, result);
            int length = Nv12Size.ByteCount(width, height);
            while (true)
            {
                byte[] pixels = GC.AllocateUninitializedArray<byte>(length);
                do
                {
                    cancellation.ThrowIfCancellationRequested();
                    result = ReadFrame(handle, pixels, pixels.Length);
                } while (result == 0);
                cancellation.ThrowIfCancellationRequested();
                if (result < 0) throw Failure("read", id, result);
                if (bt709 != 0) Nv12Color.ToLimitedBt601(pixels, width, width * height, false, true);
                receive(new ScreenFrame(pixels, width, height));
            }
        }
    }

    private static bool IsDevicePath(string path) => path.StartsWith(Prefix, StringComparison.Ordinal) &&
        path.Length > Prefix.Length && !path.AsSpan(Prefix.Length).ContainsAnyExceptInRange('0', '9');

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

    [DllImport(Library, EntryPoint = "hk_v4l2_probe")]
    private static extern int Probe(string path, [Out] byte[] name, int capacity);

    [DllImport(Library, EntryPoint = "hk_v4l2_open")]
    private static extern int Open(string path, ref int width, ref int height, int fps, out int bt709, out CameraHandle handle);

    [DllImport(Library, EntryPoint = "hk_v4l2_read")]
    private static extern int ReadFrame(CameraHandle handle, [Out] byte[] pixels, int capacity);

    [DllImport(Library, EntryPoint = "hk_v4l2_close")]
    private static extern void Close(nint handle);
}
