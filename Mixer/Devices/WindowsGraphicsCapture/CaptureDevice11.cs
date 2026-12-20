using HaishinKit.Mixer.Graphics;
using System.Runtime.InteropServices;
using HaishinKit.Interop.Windows;
using static HaishinKit.Interop.Windows.ComInterop;
using static HaishinKit.Mixer.Devices.WindowsGraphicsCapture.WgcInterop;

namespace HaishinKit.Mixer.Devices.WindowsGraphicsCapture;

// ID3D11Device and ID3D11DeviceContext slots follow d3d11.h. A single capture
// worker owns the immediate context and one reusable staging texture per source.
internal sealed unsafe class CaptureDevice11 : IDisposable
{
    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDevice(nint adapter, uint driver, nint software, uint flags,
        nint levels, uint levelCount, uint sdk, out nint device, out uint featureLevel, out nint context);
    [DllImport("d3d11.dll")]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(nint dxgi, out nint result);

    [StructLayout(LayoutKind.Sequential)]
    private struct TextureDescription
    {
        public int Width, Height, MipLevels, ArraySize, Format, SampleCount, SampleQuality;
        public int Usage, BindFlags, CpuAccessFlags, MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Mapped
    {
        public byte* Data;
        public int RowPitch, DepthPitch;
    }

    private nint device, context;
    internal nint Direct3D { get; private set; }

    internal CaptureDevice11()
    {
        try
        {
            // D3D11_CREATE_DEVICE_BGRA_SUPPORT. WARP also supports software-only systems.
            if (D3D11CreateDevice(0, 1, 0, 0x20, 0, 0, 7, out device, out _, out context) < 0)
                Check(D3D11CreateDevice(0, 5, 0, 0x20, 0, 0, 7, out device, out _, out context));
            using var dxgi = Query(device, new("54EC77FA-1377-44E6-8C32-88FD5F44C84C"));
            Check(CreateDirect3D11DeviceFromDXGIDevice(dxgi.Pointer, out var inspectable));
            using var wrapper = new ComObject(inspectable);
            Guid iid = new("A37624AB-8D5F-4650-9D3E-9EAE3D9BC670");
            Check(Marshal.QueryInterface(inspectable, in iid, out var direct3D));
            Direct3D = direct3D;
        }
        catch { Dispose(); throw; }
    }

    public void Dispose()
    {
        Close(Direct3D);
        Release(context);
        Release(device);
        Direct3D = context = device = 0;
    }

    internal nint CreateStaging(Size size)
    {
        var desc = new TextureDescription
        {
            Width = size.Width, Height = size.Height, MipLevels = 1, ArraySize = 1,
            Format = Bgra8, SampleCount = 1, Usage = 3, CpuAccessFlags = 0x20000 // STAGING, READ
        };
        nint texture;
        Check(((delegate* unmanaged[Stdcall]<nint, TextureDescription*, nint, nint*, int>)Slot(device, 5))
            (device, &desc, 0, &texture));
        return texture;
    }

    internal bool TryCopy(nint frame, nint staging, Size size, Span<byte> canvas, int stride, CaptureRect area)
    {
        using var surface = new ComObject(GetObject(frame, 6)); // IDirect3D11CaptureFrame.Surface
        using var access = Query(surface.Pointer, new("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1"));
        Guid iid = DxgiVideoDevice.TextureInterface;
        nint texture;
        Check(((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Slot(access.Pointer, 3))
            (access.Pointer, &iid, &texture));
        using var source = new ComObject(texture);
        TextureDescription desc;
        ((delegate* unmanaged[Stdcall]<nint, TextureDescription*, void>)Slot(texture, 10))(texture, &desc);
        if (desc.Format != Bgra8) throw new IOException("Unexpected WGC surface format.");
        // The compositor can still return an old pool texture during a resize.
        if (desc.Width < size.Width || desc.Height < size.Height) return false;
        int* box = stackalloc int[6] { 0, 0, 0, size.Width, size.Height, 1 };
        // CopySubresourceRegion: only the valid ContentSize, never the unused border.
        ((delegate* unmanaged[Stdcall]<nint, nint, int, int, int, int, nint, int, int*, void>)Slot(context, 46))
            (context, staging, 0, 0, 0, 0, texture, 0, box);
        Mapped map;
        Check(((delegate* unmanaged[Stdcall]<nint, nint, int, int, int, Mapped*, int>)Slot(context, 14))
            (context, staging, 0, 1, 0, &map)); // D3D11_MAP_READ
        try
        {
            if (map.RowPitch < size.Width * 4) throw new IOException("Invalid D3D row pitch.");
            var pixels = new ReadOnlySpan<byte>(map.Data, checked(map.RowPitch * size.Height));
            area.Draw(pixels, map.RowPitch, (size.Width, size.Height), canvas, stride);
            return true;
        }
        finally
        {
            ((delegate* unmanaged[Stdcall]<nint, nint, int, void>)Slot(context, 15))(context, staging, 0);
        }
    }
}
