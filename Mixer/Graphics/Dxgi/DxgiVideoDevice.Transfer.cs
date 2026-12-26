using HaishinKit.Interop.Windows;
using HaishinKit.Mixer.Video;
using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using static HaishinKit.Interop.Windows.ComInterop;

namespace HaishinKit.Mixer.Graphics;

public sealed unsafe partial class DxgiVideoDevice
{
    private static readonly Guid Device1 = new("a04bfb29-08ef-43d6-a49c-a9bdbdcbe686");

    [StructLayout(LayoutKind.Sequential)]
    private struct MappedTexture
    {
        public byte* Data;
        public uint RowPitch, DepthPitch;
    }

    private static TextureDescription Description(int width, int height) => new()
    {
        Width = (uint)width, Height = (uint)height, Format = TextureNv12, SampleCount = 1, MipLevels = 1, ArraySize = 1
    };

    /// <summary>Uploads a packed NV12 frame when a CPU effect or source requires it.</summary>
    public DxgiNv12Frame UploadNv12(int width, int height, ReadOnlySpan<byte> pixels)
        => (DxgiNv12Frame)Upload(width, height, pixels, TextureNv12);

    /// <summary>Uploads one packed limited-range BT.2020 HLG image, little-endian P010.</summary>
    public DxgiP010Frame UploadP010(int width, int height, ReadOnlySpan<byte> pixels)
        => (DxgiP010Frame)Upload(width, height, pixels, TextureP010);

    private DxgiVideoFrame Wrap(ComObject texture, int width, int height, uint format) =>
        format == TextureP010 ? new DxgiP010Frame(this, texture, width, height) :
            new DxgiNv12Frame(this, texture, width, height);

    private static int PackedBytes(int width, int height, uint format) =>
        checked(Nv12Size.ByteCount(width, height) * (format == TextureP010 ? 2 : 1));

    private DxgiVideoFrame Upload(int width, int height, ReadOnlySpan<byte> pixels, uint format)
    {
        if (pixels.Length != PackedBytes(width, height, format))
            throw new ArgumentException("Expected one complete packed image.", nameof(pixels));
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var output = AllocateEncoderTexture(width, height, format);
            fixed (byte* source = pixels)
                ((delegate* unmanaged[Stdcall]<nint, nint, uint, nint, byte*, uint, uint, void>)Slot(context.Pointer, 48))(
                    context.Pointer, output.Pointer, 0, 0, source, (uint)(format == TextureP010 ? width * 2 : width), (uint)pixels.Length);
            return GpuVideoCounters.Uploaded(Wrap(output, width, height, format));
        }
    }

    private ComObject AllocateEncoderTexture(int width, int height, uint format, uint requiredBindings = 0)
    {
        var description = Description(width, height);
        description.Format = format;
        // Some D3D11 drivers reject VIDEO_ENCODER on P010. Prefer the
        // encoder binding where available, but keep transfer textures usable.
        description.BindFlags = VideoEncoderBind | requiredBindings;
        try { return AllocateVideoTexture(description); }
        catch (ArgumentException) when (format == TextureP010)
        {
            description.BindFlags = requiredBindings;
        }
        return AllocateVideoTexture(description);
    }

    // Check driver support before selecting a texture-input MFT. No pixels are
    // mapped or submitted, and there is no full-frame host allocation.
    internal DxgiP010Frame CreateP010Probe(int width, int height)
    {
        _ = PackedBytes(width, height, TextureP010);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return new(this, AllocateEncoderTexture(width, height, TextureP010), width, height);
        }
    }

    private void Copy(nint destination, nint source) =>
        ((delegate* unmanaged[Stdcall]<nint, nint, nint, void>)Slot(context.Pointer, 47))(context.Pointer, destination, source);

    private void CopyOnDevice(nint destination, nint source)
    {
        Copy(destination, source);
        Interlocked.Increment(ref GpuVideoCounters.GpuCopies);
    }

    internal void Readback(DxgiVideoFrame frame, Span<byte> pixels)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(device.Pointer == 0, this);
            if (staging == null || stagingSize != (frame.Width, frame.Height, frame.TextureFormat))
            {
                var description = Description(frame.Width, frame.Height);
                description.Format = frame.TextureFormat;
                description.Usage = 3; // D3D11_USAGE_STAGING
                description.CpuAccessFlags = 0x20000; // D3D11_CPU_ACCESS_READ
                var next = AllocateTexture(description);
                staging?.Dispose();
                staging = next;
                stagingSize = (frame.Width, frame.Height, frame.TextureFormat);
            }
            Copy(staging.Pointer, frame.Pointer);
            MappedTexture mapped;
            Check(((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, MappedTexture*, int>)Slot(context.Pointer, 14))(
                context.Pointer, staging.Pointer, 0, 1, 0, &mapped));
            try
            {
                int rowBytes = frame.TextureFormat == TextureP010 ? frame.Width * 2 : frame.Width;
                if (mapped.Data == null || mapped.RowPitch < rowBytes)
                    throw new InvalidDataException("Invalid mapped planar texture.");
                for (int row = 0; row < frame.Height * 3 / 2; row++)
                    new ReadOnlySpan<byte>(mapped.Data + row * mapped.RowPitch, rowBytes).CopyTo(pixels[(row * rowBytes)..]);
            }
            finally
            {
                ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)Slot(context.Pointer, 15))(context.Pointer, staging.Pointer, 0);
            }
        }
    }

    private static void Acquire(nint mutex, ulong key, uint timeout)
    {
        int status = ((delegate* unmanaged[Stdcall]<nint, ulong, uint, int>)Slot(mutex, 8))(mutex, key, timeout);
        if (status == 258) throw new TimeoutException("The DXGI snapshot did not become available.");
        if (status != 0) throw new InvalidOperationException($"DXGI keyed mutex acquire failed (0x{status:X8}).");
    }

    private void Publish(nint mutex, ulong key)
    {
        ((delegate* unmanaged[Stdcall]<nint, void>)Slot(context.Pointer, 111))(context.Pointer);
        Check(((delegate* unmanaged[Stdcall]<nint, ulong, int>)Slot(mutex, 9))(mutex, key));
    }

    internal SafeFileHandle Export(DxgiVideoFrame frame)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(frame.Pointer == 0, frame);
            var description = Description(frame.Width, frame.Height);
            description.Format = frame.TextureFormat;
            description.BindFlags = ShaderResourceBind;
            description.MiscFlags = SharedKeyedMutex | SharedNtHandle;
            using var shared = AllocateTexture(description);
            using var mutex = Query(shared.Pointer, MutexInterface);
            using var resource = Query(shared.Pointer, ResourceInterface);
            Acquire(mutex.Pointer, 0, 0);
            try { CopyOnDevice(shared.Pointer, frame.Pointer); }
            finally { Publish(mutex.Pointer, 1); }
            nint handle;
            Check(((delegate* unmanaged[Stdcall]<nint, nint, uint, nint, nint*, int>)Slot(resource.Pointer, 13))(
                resource.Pointer, 0, 0x80000001, 0, &handle));
            return new SafeFileHandle(handle, ownsHandle: true);
        }
    }

    /// <summary>Opens a one-use NV12 snapshot exported on the same adapter.
    /// Supply a locally duplicated NT handle and dispose it after this call. No handle ownership is transferred.</summary>
    public DxgiNv12Frame ImportNv12(SafeFileHandle handle, ulong adapterLuid, int width, int height, uint timeoutMilliseconds = 100)
        => (DxgiNv12Frame)Import(handle, adapterLuid, width, height, timeoutMilliseconds, TextureNv12);

    /// <summary>Opens a one-use P010 HLG snapshot on the same adapter. The caller owns the handle.</summary>
    public DxgiP010Frame ImportP010(SafeFileHandle handle, ulong adapterLuid, int width, int height, uint timeoutMilliseconds = 100)
        => (DxgiP010Frame)Import(handle, adapterLuid, width, height, timeoutMilliseconds, TextureP010);

    private DxgiVideoFrame Import(SafeFileHandle handle, ulong adapterLuid, int width, int height, uint timeoutMilliseconds, uint format)
    {
        ArgumentNullException.ThrowIfNull(handle);
        if (handle.IsInvalid || handle.IsClosed) throw new ArgumentException("Invalid NT handle.", nameof(handle));
        if (adapterLuid != AdapterLuid) throw new NotSupportedException("DXGI adapter mismatch.");
        if (timeoutMilliseconds > 5000) throw new ArgumentOutOfRangeException(nameof(timeoutMilliseconds));
        _ = PackedBytes(width, height, format);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            using var device1 = Query(device.Pointer, Device1);
            Guid iid = TextureInterface;
            nint pointer;
            bool added = false;
            try
            {
                handle.DangerousAddRef(ref added);
                Check(((delegate* unmanaged[Stdcall]<nint, nint, Guid*, nint*, int>)Slot(device1.Pointer, 48))(
                    device1.Pointer, handle.DangerousGetHandle(), &iid, &pointer));
            }
            finally { if (added) handle.DangerousRelease(); }
            using var shared = new ComObject(pointer);
            var desc = Describe(pointer);
            if (desc.Format != format || desc.Width != width || desc.Height != height ||
                desc.ArraySize != 1 || desc.MipLevels != 1 || desc.SampleCount != 1 ||
                (desc.MiscFlags & (SharedKeyedMutex | SharedNtHandle)) != (SharedKeyedMutex | SharedNtHandle))
                throw new InvalidDataException("Unexpected DXGI snapshot descriptor.");
            using var mutex = Query(pointer, MutexInterface);
            var local = AllocateEncoderTexture(width, height, format);
            try
            {
                Acquire(mutex.Pointer, 1, timeoutMilliseconds);
                try { CopyOnDevice(local.Pointer, pointer); }
                finally { Publish(mutex.Pointer, 2); }
                return Wrap(local, width, height, format);
            }
            catch { local.Dispose(); throw; }
        }
    }

    internal DxgiVideoFrame CopyDecodedTexture(nint texture, uint index, bool p010,
        (int Left, int Top, int Width, int Height) crop)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            nint producer;
            ((delegate* unmanaged[Stdcall]<nint, nint*, void>)Slot(texture, 3))(texture, &producer);
            using var sourceDevice = new ComObject(producer);
            if (producer != device.Pointer) throw new NotSupportedException("Decoder used a different D3D11 device.");
            var desc = Describe(texture);
            var (left, top, width, height) = crop;
            uint format = p010 ? TextureP010 : TextureNv12;
            _ = PackedBytes(width, height, format);
            if (desc.Format != format || desc.MipLevels != 1 || desc.SampleCount != 1 || index >= desc.ArraySize ||
                left < 0 || top < 0 || ((left | top) & 1) != 0 ||
                left + (long)width > desc.Width || top + (long)height > desc.Height)
                throw new InvalidDataException("Unexpected decoder surface or display aperture.");
            var local = AllocateEncoderTexture(width, height, format);
            uint* box = stackalloc uint[6] { (uint)left, (uint)top, 0, (uint)(left + width), (uint)(top + height), 1 };
            ((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, uint, nint, uint, uint*, void>)Slot(context.Pointer, 46))(
                context.Pointer, local.Pointer, 0, 0, 0, 0, texture, index, box);
            Interlocked.Increment(ref GpuVideoCounters.GpuCopies);
            return Wrap(local, width, height, format);
        }
    }

    private static TextureDescription Describe(nint texture)
    {
        TextureDescription description;
        ((delegate* unmanaged[Stdcall]<nint, TextureDescription*, void>)Slot(texture, 10))(texture, &description);
        return description;
    }
}
