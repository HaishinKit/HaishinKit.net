#if !WINDOWS
using System.ComponentModel;
using System.Runtime.InteropServices;
using HaishinKit.Mixer.Devices;
using Microsoft.Win32.SafeHandles;

namespace HaishinKit.Mixer.Outputs;

/// <summary>Writes tightly packed NV12 frames to a Linux v4l2loopback node.</summary>
/// <remarks>Reuse the connector or share a producer lease across rapid restarts of the same endpoint.</remarks>
public sealed class V4L2VirtualCameraConnector : IVirtualCameraConnector
{
    private const string Library = "hkv4l2";
    private readonly MediaDevice device;
    private readonly SemaphoreSlim lease;

    public V4L2VirtualCameraConnector(MediaDevice device, SemaphoreSlim? lease = null)
    {
        ArgumentNullException.ThrowIfNull(device);
        if (device.Kind != MediaDeviceKind.VirtualCamera || !V4L2Devices.IsDevicePath(device.Id))
            throw new ArgumentException("Expected a virtual camera at /dev/videoN.", nameof(device));
        this.device = device;
        this.lease = lease ?? new SemaphoreSlim(1, 1);
    }

    /// <summary>Lists writable loopback nodes. Open negotiates the specific NV12 format and dimensions.</summary>
    public static IReadOnlyList<MediaDevice> ListDevices()
    {
        RequireLinux();
        return V4L2Devices.Linux.ListOutputs();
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
        return VirtualCameraConnection.Open(lease, cancellationToken, () =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new Connection(device.Id, width, height);
        });
    }

    internal sealed class Connection : VirtualCameraConnection
    {
        private readonly OutputHandle handle;
        private readonly string path;
        private readonly int frameBytes;

        public override bool RepeatLastFrame => false;

        internal Connection(string path, int width, int height)
        {
            this.path = path;
            frameBytes = Video.Nv12Size.ByteCount(width, height);
            int result = OpenNative(path, width, height, out handle);
            if (result < 0)
            {
                handle.Dispose();
                throw Failure("open", path, result);
            }
        }

        public override bool Write(ReadOnlyMemory<byte> nv12, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return WriteFrame(nv12.Span);
        }

        internal unsafe bool WriteFrame(ReadOnlySpan<byte> nv12)
        {
            ThrowIfDisposed();
            if (nv12.Length != frameBytes) throw new ArgumentException("Unexpected NV12 frame size.", nameof(nv12));
            fixed (byte* pixels = nv12)
            {
                int result = WriteNative(handle, pixels, nv12.Length);
                if (result < 0) throw Failure("write", path, result);
                return result > 0;
            }
        }

        protected override void Close() => handle.Dispose();
    }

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

    [DllImport(Library, EntryPoint = "hk_v4l2_output_open")]
    private static extern int OpenNative(string path, int width, int height, out OutputHandle handle);

    [DllImport(Library, EntryPoint = "hk_v4l2_output_write")]
    private static extern unsafe int WriteNative(OutputHandle handle, byte* pixels, int length);

    [DllImport(Library, EntryPoint = "hk_v4l2_output_close")]
    private static extern void Close(nint handle);
}
#endif
