using HaishinKit.Interop.Windows;
using HaishinKit.Mixer.Video;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using static HaishinKit.Interop.Windows.ComInterop;

namespace HaishinKit.Mixer.Graphics;

/// <summary>The D3D11 device shared by Vulkan composition and the hardware video encoder.</summary>
public sealed unsafe partial class DxgiVideoDevice : IDisposable
{
    internal const uint TextureNv12 = 103, TextureP010 = 104;
    private const uint TextureR32UInt = 42;
    private const uint SharedKeyedMutex = 0x100;
    private const uint SharedNtHandle = 0x800;
    private const uint ShaderResourceBind = 0x8;
    private const uint UnorderedAccessBind = 0x80;
    private const uint VideoEncoderBind = 0x400;
    internal static readonly Guid TextureInterface = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
    private static readonly Guid MultithreadInterface = new("9b7e4e00-342c-4106-a19f-4f2704f689f0");
    private static readonly Guid DxgiDeviceInterface = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
    private static readonly Guid ResourceInterface = new("30961379-4609-4a41-998e-54fe567ee0c1");
    private static readonly Guid MutexInterface = new("9d8e1289-d7b3-465f-8126-250e349af85d");
    private readonly ComObject device;
    private readonly ComObject context;
    private DxgiNv12Unpacker? unpacker, p010Unpacker;
    private readonly object gate = new();
    private ComObject? staging;
    private (int Width, int Height, uint Format) stagingSize;

    private int references;
    private volatile bool disposed;
    internal nint DevicePointer => disposed ? 0 : device.Pointer;
    public ulong AdapterLuid { get; }

    // A cancelled playback worker can still be creating its device manager
    // while the window releases this shared device.
    internal ComObject RetainDevice()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            Marshal.AddRef(device.Pointer);
            return new ComObject(device.Pointer);
        }
    }

    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDevice(nint adapter, uint driver, nint software, uint flags,
        nint levels, uint levelCount, uint sdk, out nint device, out uint featureLevel, out nint context);

    [StructLayout(LayoutKind.Sequential)]
    private struct TextureDescription
    {
        public uint Width, Height, MipLevels, ArraySize, Format, SampleCount, SampleQuality;
        public uint Usage, BindFlags, CpuAccessFlags, MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AdapterDescription
    {
        public fixed char Name[128];
        public uint Vendor, Device, Subsystem, Revision;
        public nuint DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
        public uint LuidLow, LuidHigh, Flags;
        public readonly ulong Luid => ((ulong)LuidHigh << 32) | LuidLow;
    }

    public DxgiVideoDevice()
    {
        var preference = GpuVideoDevices.Bind();
        using var selected = FindAdapter(preference);
        // D3D_DRIVER_TYPE_UNKNOWN is required with an explicit adapter.
        CheckResourceCreation(D3D11CreateDevice(selected?.Pointer ?? 0, selected == null ? 1u : 0u, 0, 0x800,
            0, 0, 7, out nint d3d, out _, out nint immediate));
        device = new ComObject(d3d);
        context = new ComObject(immediate);
        try
        {
            using ComObject multithread = Query(context.Pointer, MultithreadInterface);
            ((delegate* unmanaged[Stdcall]<nint, int, int>)Slot(multithread.Pointer, 5))(multithread.Pointer, 1);
            using ComObject dxgi = Query(device.Pointer, DxgiDeviceInterface);
            nint adapterPointer;
            Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(dxgi.Pointer, 7))(dxgi.Pointer, &adapterPointer));
            using var adapter = new ComObject(adapterPointer);
            AdapterDescription description;
            Check(((delegate* unmanaged[Stdcall]<nint, AdapterDescription*, int>)Slot(adapter.Pointer, 8))(adapter.Pointer, &description));
            AdapterLuid = description.Luid;
            if (preference != null && preference.NativeId != AdapterLuid)
                throw new NotSupportedException("D3D11 returned a different adapter than requested.");
        }
        catch
        {
            context.Dispose();
            device.Dispose();
            throw;
        }
    }

    private ComObject CreateTexture(int width, int height, bool shared)
    {
        var description = new TextureDescription
        {
            Width = (uint)width, Height = (uint)height, MipLevels = 1, ArraySize = 1, Format = shared ? TextureR32UInt : TextureNv12,
            SampleCount = 1, BindFlags = shared ? ShaderResourceBind : VideoEncoderBind | UnorderedAccessBind,
            MiscFlags = shared ? SharedKeyedMutex | SharedNtHandle : 0
        };
        return shared ? AllocateTexture(description) : AllocateVideoTexture(description);
    }

    private ComObject AllocateTexture(TextureDescription description)
    {
        ObjectDisposedException.ThrowIf(device.Pointer == 0, this);
        nint texture;
        CheckResourceCreation(((delegate* unmanaged[Stdcall]<nint, TextureDescription*, nint, nint*, int>)Slot(device.Pointer, 5))(
            device.Pointer, &description, 0, &texture));
        return new ComObject(texture);
    }

    // E_OUTOFMEMORY from D3D11 resource creation is a native allocation failure. Let the
    // caller use packed composition without treating managed heap exhaustion as recoverable.
    internal static void CheckResourceCreation(int status)
    {
        if (status == unchecked((int)0x8007000E))
            throw new COMException("D3D11 cannot allocate the requested resource.", status);
        Check(status);
    }

    internal DxgiSharedPackedSurface CreateSharedTexture(int width, int height)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return CreateSharedTextureCore(width, height);
        }
    }

    private DxgiSharedPackedSurface CreateSharedTextureCore(int width, int height)
    {
        ComObject texture = CreateTexture(width, height, shared: true);
        ComObject? mutex = null;
        try
        {
            mutex = Query(texture.Pointer, MutexInterface);
            using ComObject resource = Query(texture.Pointer, ResourceInterface);
            nint shared;
            Check(((delegate* unmanaged[Stdcall]<nint, nint, uint, nint, nint*, int>)Slot(resource.Pointer, 13))(
                resource.Pointer, 0, 0x80000001, 0, &shared));
            return new DxgiSharedPackedSurface(texture, mutex, new SafeFileHandle(shared, true));
        }
        catch
        {
            mutex?.Dispose();
            texture.Dispose();
            throw;
        }
    }

    // The decoder writes a private R32_UINT texture. Its callback returns only
    // after the producer has relinquished the resource to D3D11.
    internal DxgiVideoFrame? CopyPacked(int width, int height, bool p010, nint source,
        Func<nint, nint, int> fill)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            using var packed = AllocateTexture(new TextureDescription
            {
                Width = (uint)(width * (p010 ? 2 : 1) + 3) / 4, Height = (uint)(height * 3 / 2),
                MipLevels = 1, ArraySize = 1, Format = TextureR32UInt, SampleCount = 1, BindFlags = ShaderResourceBind
            });
            if (fill(source, packed.Pointer) == 0) return null;
            var shader = p010 ? p010Unpacker ??= new DxgiNv12Unpacker(device.Pointer, true)
                : unpacker ??= new DxgiNv12Unpacker(device.Pointer);
            var output = AllocateEncoderTexture(width, height, p010 ? TextureP010 : TextureNv12, UnorderedAccessBind);
            try
            {
                shader.Record(device.Pointer, context.Pointer, packed.Pointer, output.Pointer, width, height);
                ((delegate* unmanaged[Stdcall]<nint, void>)Slot(context.Pointer, 111))(context.Pointer);
                Check(((delegate* unmanaged[Stdcall]<nint, int>)Slot(device.Pointer, 39))(device.Pointer));
                return Wrap(output, width, height, p010 ? TextureP010 : TextureNv12);
            }
            catch { output.Dispose(); throw; }
        }
    }

    internal DxgiNv12Frame UnpackForEncoder(DxgiSharedPackedSurface surface, int width, int height)
    {
        lock (gate) return UnpackCore(surface, width, height);
    }

    private DxgiNv12Frame UnpackCore(DxgiSharedPackedSurface surface, int width, int height)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ComObject output = CreateTexture(width, height, shared: false);
        try
        {
            nint mutex = surface.Mutex.Pointer;
            int status = ((delegate* unmanaged[Stdcall]<nint, ulong, uint, int>)Slot(mutex, 8))(mutex, 1, 3000);
            if (status != 0)
                throw new InvalidOperationException($"DXGI keyed mutex acquire failed (0x{status:X8}).");
            try
            {
                unpacker ??= new DxgiNv12Unpacker(device.Pointer);
                unpacker.Record(device.Pointer, context.Pointer, surface.Texture.Pointer, output.Pointer, width, height);
                ((delegate* unmanaged[Stdcall]<nint, void>)Slot(context.Pointer, 111))(context.Pointer);
            }
            finally
            {
                Check(((delegate* unmanaged[Stdcall]<nint, ulong, int>)Slot(mutex, 9))(mutex, 0));
            }
            return new DxgiNv12Frame(this, output, width, height);
        }
        catch
        {
            output.Dispose();
            throw;
        }
    }

    // A decoder can close while the output queue still owns a texture. Keep the
    // readback context usable until the final independently retained frame is released.
    internal void AddFrame()
    {
        lock (gate) references++;
    }

    internal void ReleaseFrame()
    {
        lock (gate)
            if (--references == 0 && disposed) ReleaseDevice();
    }

    private void ReleaseDevice()
    {
        staging?.Dispose();
        context.Dispose();
        device.Dispose();
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            blend?.Dispose();
            hlgBlend?.Dispose();
            unpacker?.Dispose();
            p010Unpacker?.Dispose();
            if (references == 0) ReleaseDevice();
        }
    }
}

internal sealed record DxgiSharedPackedSurface(ComObject Texture, ComObject Mutex, SafeFileHandle Handle) : IDisposable
{
    public void Dispose()
    {
        Handle.Dispose();
        Mutex.Dispose();
        Texture.Dispose();
    }
}

/// <summary>An immutable D3D11 image. Each reference keeps its readback resources alive.</summary>
public abstract class DxgiVideoFrame : GpuVideoFrame
{
    private ComObject? texture;
    internal nint Pointer => texture?.Pointer ?? 0;
    internal DxgiVideoDevice Owner { get; }
    internal uint TextureFormat => Format == VideoLayerFormat.P010HlgBt2020 ? DxgiVideoDevice.TextureP010 : DxgiVideoDevice.TextureNv12;
    private protected DxgiVideoFrame(DxgiVideoDevice owner, ComObject texture, int width, int height, VideoLayerFormat format)
        : base(width, height, format, VideoSurfaceStorage.DxgiTexture)
    {
        Owner = owner;
        owner.AddFrame();
        this.texture = texture;
    }

    /// <summary>Checks texture identity. Distinct devices on the same adapter are not interchangeable.</summary>
    public bool IsOnDevice(DxgiVideoDevice device) =>
        Pointer != 0 && ReferenceEquals(Owner, device) && Owner.DevicePointer != 0;

    private protected ComObject RetainTexture()
    {
        ObjectDisposedException.ThrowIf(Pointer == 0, this);
        Marshal.AddRef(Pointer);
        return new ComObject(Pointer);
    }

    public override bool TryCopyTo(Span<byte> destination)
    {
        ObjectDisposedException.ThrowIf(Pointer == 0, this);
        if (destination.Length < ByteCount) return false;
        Owner.Readback(this, destination);
        Interlocked.Increment(ref GpuVideoCounters.FrameReadbacks);
        return true;
    }

    /// <summary>Exports a GPU snapshot. Transfer the NT handle with DuplicateHandle over a trusted channel.</summary>
    public SafeFileHandle Export() => Owner.Export(this);

    public override void Dispose()
    {
        if (Interlocked.Exchange(ref texture, null) is not { } active) return;
        active.Dispose();
        Owner.ReleaseFrame();
    }
}

/// <summary>Limited-range BT.601 NV12 texture.</summary>
public sealed partial class DxgiNv12Frame : DxgiVideoFrame
{
    internal DxgiNv12Frame(DxgiVideoDevice owner, ComObject texture, int width, int height)
        : base(owner, texture, width, height, VideoLayerFormat.Nv12Bt601) { }

    public override DxgiNv12Frame Retain() => new(Owner, RetainTexture(), Width, Height);
}

/// <summary>Limited-range BT.2020 HLG P010 texture.</summary>
public sealed partial class DxgiP010Frame : DxgiVideoFrame
{
    internal DxgiP010Frame(DxgiVideoDevice owner, ComObject texture, int width, int height)
        : base(owner, texture, width, height, VideoLayerFormat.P010HlgBt2020) { }

    public override DxgiP010Frame Retain() => new(Owner, RetainTexture(), Width, Height);
}
