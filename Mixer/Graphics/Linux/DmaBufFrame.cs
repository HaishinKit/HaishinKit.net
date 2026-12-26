#if !WINDOWS
using HaishinKit.Codecs.Linux;
using System.Runtime.InteropServices;
using System.Net.Sockets;
using HaishinKit.Mixer.Video;
using Microsoft.Win32.SafeHandles;

namespace HaishinKit.Mixer.Graphics;

/// <summary>Size and DRM modifier of a separate UV plane object.</summary>
public readonly record struct DmaBufObject(uint Size, ulong Modifier);

/// <summary>DRM PRIME layout with object-relative plane offsets. Surface dimensions include
/// driver padding. Size and Modifier describe the first object, including both planes when shared.</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly record struct DmaBufLayout(int Width, int Height, VideoLayerFormat Format, uint Size,
    ulong Modifier, uint YOffset, uint YStride, uint UVOffset, uint UVStride, int SurfaceWidth, int SurfaceHeight)
{
    /// <summary>Checks both planes as a single-object layout.</summary>
    public bool IsValid => IsValidFor(null);

    /// <summary>Checks plane bounds and alignment for a shared object or separate UV object.</summary>
    public bool IsValidFor(DmaBufObject? uvObject)
    {
        if (Width < 2 || Height < 2 || Width > SurfaceWidth || Height > SurfaceHeight ||
            SurfaceWidth > 8192 || SurfaceHeight > 8192 ||
            ((Width | Height | SurfaceWidth | SurfaceHeight) & 1) != 0 ||
            Format is not (VideoLayerFormat.Nv12Bt601 or VideoLayerFormat.P010HlgBt2020)) return false;
        bool p010 = Format == VideoLayerFormat.P010HlgBt2020;
        if (p010 && ((YOffset | YStride | UVOffset | UVStride) & 1) != 0) return false;
        uint bytes = (uint)SurfaceWidth * (p010 ? 2u : 1u);
        return YStride >= bytes && UVStride >= bytes &&
            YOffset + (long)YStride * (SurfaceHeight - 1) + bytes <= (uvObject.HasValue ? Size : UVOffset) &&
            UVOffset + (long)UVStride * (SurfaceHeight / 2 - 1) + bytes <= (uvObject?.Size ?? Size);
    }
}

/// <summary>A completed Linux VA-API surface with a DRM PRIME 2 export.</summary>
/// <remarks>Use with trusted peers. A duplicate file descriptor does not reserve a decoder slot.
/// Retain the source frame until all consumers have released it, including any delayed encoder work.</remarks>
public sealed unsafe class DmaBufFrame : GpuVideoFrame
{
    internal sealed class Handle() : SafeHandleZeroOrMinusOneIsInvalid(true)
    {
        protected override bool ReleaseHandle() { hk_va_surface_release(handle); return true; }
    }

    // Older bridges support separate P010 planes only. Opt in once so a newer
    // bridge also preserves single-object NV12 for older managed clients.
    static readonly Lazy<bool> splitNv12 = new(() =>
    {
        if (!VaapiDevice.SupportsPlaneObjects) return false;
        try { hk_va_surface_enable_split_nv12(); return true; }
        catch (EntryPointNotFoundException) { return false; }
    });

    internal static bool SupportsPlaneObjects(VideoLayerFormat format) =>
        format == VideoLayerFormat.Nv12Bt601 ? splitNv12.Value : VaapiDevice.SupportsPlaneObjects;

    internal static void RequireBridge()
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("DMA-BUF requires Linux.");
        try
        {
            VaapiDevice.Configure();
            int size = hk_va_surface_abi();
            if (size != sizeof(DmaBufLayout))
                throw new NotSupportedException("DMA-BUF layout mismatch.",
                    new BadImageFormatException($"hkvaapi reported {size} bytes for a {sizeof(DmaBufLayout)}-byte layout."));
            _ = splitNv12.Value;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            throw new NotSupportedException("DMA-BUF requires the updated hkvaapi bridge.", e);
        }
    }

    internal Handle Image { get; }
    public DmaBufLayout Layout { get; }

    public DmaBufObject? UVObject { get; }

    // Consumes one native reference. Only a completed frame takes ownership,
    // even when the bridge throws while describing the UV object.
    internal static DmaBufFrame? TryAdopt(Handle image, in DmaBufLayout layout,
        VideoLayerFormat? expectedFormat = null, (int Width, int Height)? expectedSize = null)
    {
        DmaBufFrame? frame = null;
        try
        {
            if (image.IsInvalid) return null;
            DmaBufObject? uvObject = null;
            if (SupportsPlaneObjects(layout.Format))
            {
                uint size = hk_va_surface_uv_object(image, out ulong modifier);
                if (size != 0) uvObject = new(size, modifier);
            }
            if (!layout.IsValidFor(uvObject) ||
                expectedFormat is { } format && layout.Format != format ||
                expectedSize is { } dimensions && (layout.Width, layout.Height) != dimensions)
                return null;
            frame = new DmaBufFrame(image, layout, uvObject);
            return frame;
        }
        finally
        {
            if (frame == null) image.Dispose();
        }
    }

    internal DmaBufFrame(Handle image, DmaBufLayout layout, DmaBufObject? uvObject = null)
        : base(layout.Width, layout.Height, layout.Format, VideoSurfaceStorage.DmaBuf)
    {
        Layout = layout;
        UVObject = uvObject;
        Image = image;
    }

    /// <summary>Imports a borrowed DMA-BUF descriptor on the selected render node. The sender must
    /// finish writing and synchronize the image before sending its descriptor.</summary>
    public static DmaBufFrame Import(DmaBufLayout layout, SafeFileHandle fd)
    {
        ArgumentNullException.ThrowIfNull(fd);
        if (!layout.IsValid) throw new ArgumentException("Unsupported DMA-BUF layout.", nameof(layout));
        if (fd.IsInvalid) throw new ArgumentException("Invalid file descriptor.", nameof(fd));
        RequireBridge();
        var image = hk_va_surface_import(in layout, fd);
        if (!image.IsInvalid) return new DmaBufFrame(image, layout);
        image.Dispose();
        throw VaapiDevice.Unavailable("The VA-API device rejected this DMA-BUF.");
    }

    /// <summary>Imports two borrowed NV12 or P010 objects, one per plane, in Y then UV order.</summary>
    public static DmaBufFrame Import(DmaBufLayout layout, SafeFileHandle yFd, DmaBufObject uvObject, SafeFileHandle uvFd)
    {
        ArgumentNullException.ThrowIfNull(yFd);
        ArgumentNullException.ThrowIfNull(uvFd);
        if (!layout.IsValidFor(uvObject)) throw new ArgumentException("Invalid two-object DMA-BUF layout.", nameof(layout));
        if (yFd.IsInvalid || uvFd.IsInvalid) throw new ArgumentException("Invalid file descriptor.");
        RequireBridge();
        if (!SupportsPlaneObjects(layout.Format)) throw VaapiDevice.Unavailable("Separate planes require a newer hkvaapi bridge.");
        var image = hk_va_surface_import_split(in layout, yFd, uvFd, uvObject.Size, uvObject.Modifier);
        if (!image.IsInvalid) return new DmaBufFrame(image, layout, uvObject);
        image.Dispose();
        throw VaapiDevice.Unavailable("The VA-API device rejected the separate DMA-BUF plane objects.");
    }

    /// <summary>Duplicates a single-object frame. Use Export(0) and Export(1) when UVObject is present.</summary>
    public SafeFileHandle Export() => UVObject.HasValue
        ? throw new InvalidOperationException("Export both Y and UV objects separately.") : Export(0);

    /// <summary>Returns an independently owned close-on-exec descriptor. Dispose after sending via SCM_RIGHTS.</summary>
    public SafeFileHandle Export(int objectIndex)
    {
        if (objectIndex < 0 || objectIndex > (UVObject.HasValue ? 1 : 0))
            throw new ArgumentOutOfRangeException(nameof(objectIndex));
        int fd = DuplicateDescriptor(objectIndex);
        return fd >= 0 ? new SafeFileHandle(fd, ownsHandle: true) : throw new IOException("DMA-BUF duplication failed.");
    }

    // Synchronous interop callers must close successful duplicates in a finally block.
    internal int DuplicateDescriptor(int objectIndex) => UVObject.HasValue
        ? hk_va_surface_export_object(Image, objectIndex)
        : objectIndex == 0 ? hk_va_surface_export(Image) : -1;

    static void CheckSocket(Socket socket)
    {
        ArgumentNullException.ThrowIfNull(socket);
        if (socket.AddressFamily != AddressFamily.Unix || socket.SocketType != SocketType.Seqpacket)
            throw new ArgumentException("A connected Unix SOCK_SEQPACKET socket is required.", nameof(socket));
    }

    /// <summary>Nonblocking SCM_RIGHTS transfer to a trusted connected Unix SOCK_SEQPACKET peer.</summary>
    /// <remarks>Retain this frame until the peer acknowledges completion. If the queue is full
    /// this call throws IOException. Use a dedicated bounded channel for preview traffic.</remarks>
    public void Send(Socket connectedSeqpacket)
    {
        CheckSocket(connectedSeqpacket);
        if (hk_va_surface_send(Image, connectedSeqpacket.SafeHandle) != 0)
            throw new IOException("Could not send the DMA-BUF descriptor.");
    }

    /// <summary>Receives a ready packet without waiting. Only accept trusted peers.
    /// Acknowledge only after releasing all uses, including pending encoder inputs.</summary>
    public static DmaBufFrame Receive(Socket connectedSeqpacket)
    {
        CheckSocket(connectedSeqpacket);
        RequireBridge();
        var image = hk_va_surface_receive(connectedSeqpacket.SafeHandle, out var layout);
        return TryAdopt(image, layout) ?? throw new IOException("No valid, importable DMA-BUF packet available.");
    }

    [DllImport(Library)] static extern int hk_va_surface_send(Handle image, SafeSocketHandle socket);
    [DllImport(Library)] static extern Handle hk_va_surface_receive(SafeSocketHandle socket, out DmaBufLayout layout);

    public override DmaBufFrame Retain() => new(hk_va_surface_retain(Image), Layout, UVObject);

    public override bool TryCopyTo(Span<byte> destination)
    {
        if (destination.Length < ByteCount) return false;
        fixed (byte* output = destination)
            return GpuVideoCounters.Readback(hk_va_surface_copy(Image, output, destination.Length) == 0);
    }

    public override void Dispose() => Image.Dispose();

    const string Library = "hkvaapi";
    [DllImport(Library)] static extern int hk_va_surface_abi();
    [DllImport(Library)] static extern void hk_va_surface_enable_split_nv12();
    [DllImport(Library)] static extern Handle hk_va_surface_import(in DmaBufLayout layout, SafeFileHandle fd);
    [DllImport(Library)] static extern int hk_va_surface_export(Handle image);
    [DllImport(Library)] static extern int hk_va_surface_export_object(Handle image, int index);
    [DllImport(Library)] static extern uint hk_va_surface_uv_object(Handle image, out ulong modifier);
    [DllImport(Library)] static extern Handle hk_va_surface_import_split(in DmaBufLayout layout,
        SafeFileHandle yFd, SafeFileHandle uvFd, uint uvSize, ulong uvModifier);
    [DllImport(Library)] static extern Handle hk_va_surface_retain(Handle image);
    [DllImport(Library)] static extern void hk_va_surface_release(nint image);
    [DllImport(Library)] static extern int hk_va_surface_copy(Handle image, byte* dest, int capacity);
}
#endif
