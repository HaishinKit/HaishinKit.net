#if !WINDOWS
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using HaishinKit.Mixer.Devices;
using Microsoft.Win32.SafeHandles;

namespace HaishinKit.Mixer.Outputs;

/// <summary>Writes tightly packed NV12 frames to a Linux v4l2loopback node.</summary>
/// <remarks>Reuse the connector or share a producer lease across rapid restarts of the same endpoint.</remarks>
public sealed class V4L2VirtualCameraConnector : IVirtualCameraConnector
{
    private const string Library = "hkv4l2";
    private const string Prefix = "/dev/video";
    private readonly MediaDevice device;
    private readonly SemaphoreSlim lease;

    public V4L2VirtualCameraConnector(MediaDevice device, SemaphoreSlim? lease = null)
    {
        ArgumentNullException.ThrowIfNull(device);
        if (device.Kind != MediaDeviceKind.VirtualCamera || !IsDevicePath(device.Id))
            throw new ArgumentException("Expected a virtual camera at /dev/videoN.", nameof(device));
        this.device = device;
        this.lease = lease ?? new SemaphoreSlim(1, 1);
    }

    /// <summary>Lists writable loopback nodes. Open negotiates the specific NV12 format and dimensions.</summary>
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
            devices.Add(new MediaDevice(path, name.Length == 0 ? path : name, MediaDeviceKind.VirtualCamera));
        }
        return devices;
    }

    public IVirtualCameraConnection Open(VirtualCameraVideoFormat format, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(format);
        return Open(format.Width, format.Height, cancellationToken);
    }

    // The original synchronous mixer API also accepts dimensions above the shared worker limit.
    internal Connection Open(int width, int height, CancellationToken cancellationToken)
    {
        RequireLinux();
        lease.Wait(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new Connection(device.Id, width, height, lease);
        }
        catch
        {
            lease.Release();
            throw;
        }
    }

    internal sealed class Connection : IVirtualCameraConnection
    {
        private readonly OutputHandle handle;
        private readonly string path;
        private readonly SemaphoreSlim lease;
        private readonly int frameBytes;
        private int disposed;

        public bool RepeatLastFrame => false;

        internal Connection(string path, int width, int height, SemaphoreSlim lease)
        {
            this.path = path;
            this.lease = lease;
            frameBytes = Video.Nv12Size.ByteCount(width, height);
            int result = OpenNative(path, width, height, out handle);
            if (result < 0)
            {
                handle.Dispose();
                throw Failure("open", path, result);
            }
        }

        public bool Write(ReadOnlyMemory<byte> nv12, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return WriteFrame(nv12.Span);
        }

        internal unsafe bool WriteFrame(ReadOnlySpan<byte> nv12)
        {
            ObjectDisposedException.ThrowIf(disposed != 0, this);
            if (nv12.Length != frameBytes) throw new ArgumentException("Unexpected NV12 frame size.", nameof(nv12));
            fixed (byte* pixels = nv12)
            {
                int result = WriteNative(handle, pixels, nv12.Length);
                if (result < 0) throw Failure("write", path, result);
                return result > 0;
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            try { handle.Dispose(); }
            finally { lease.Release(); }
        }
    }

    private static bool IsDevicePath(string path) => path != null && path.StartsWith(Prefix, StringComparison.Ordinal) &&
        path.Length > Prefix.Length && !path.AsSpan(Prefix.Length).ContainsAnyExceptInRange('0', '9');

    internal static void RequireLinux()
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Virtual camera output requires Linux.");
    }

    private static IOException Failure(string operation, string path, int result) =>
        new($"Virtual camera {operation} failed for {path}: {new Win32Exception(-result).Message} (errno {-result}).");

    private sealed class OutputHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public OutputHandle() : base(true) { }
        protected override bool ReleaseHandle()
        {
            V4L2VirtualCameraConnector.Close(handle);
            return true;
        }
    }

    [DllImport(Library, EntryPoint = "hk_v4l2_output_probe")]
    private static extern int Probe(string path, [Out] byte[] name, int capacity);

    [DllImport(Library, EntryPoint = "hk_v4l2_output_open")]
    private static extern int OpenNative(string path, int width, int height, out OutputHandle handle);

    [DllImport(Library, EntryPoint = "hk_v4l2_output_write")]
    private static extern unsafe int WriteNative(OutputHandle handle, byte* pixels, int length);

    [DllImport(Library, EntryPoint = "hk_v4l2_output_close")]
    private static extern void Close(nint handle);
}
#endif
