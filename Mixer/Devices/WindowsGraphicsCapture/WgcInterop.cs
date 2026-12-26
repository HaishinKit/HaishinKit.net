using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using ComObject = HaishinKit.Interop.Windows.ComObject;
using static HaishinKit.Interop.Windows.ComInterop;

namespace HaishinKit.Mixer.Devices.WindowsGraphicsCapture;

// WinRT ABI from windows.graphics.capture.h and windows.graphics.capture.interop.h.
// Keep the SDK's net10.0-windows target independent of a particular Windows SDK projection.
internal static unsafe partial class WgcInterop
{
    internal const int Bgra8 = 87; // DXGI_FORMAT_B8G8R8A8_UNORM
    internal const int Buffers = 2;
    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct Size(int Width, int Height);

    [DllImport("combase.dll")] internal static extern int RoInitialize(int type);
    [DllImport("combase.dll")] internal static extern void RoUninitialize();
    [DllImport("combase.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int WindowsCreateString(string value, int length, out nint handle);
    [DllImport("combase.dll")] private static extern int WindowsDeleteString(nint handle);
    [DllImport("combase.dll")] private static extern int RoGetActivationFactory(nint name, in Guid iid, out nint result);

    private static int GetFactory(string name, Guid iid, out nint result)
    {
        result = 0;
        int hr = WindowsCreateString(name, name.Length, out var text);
        if (hr < 0) return hr;
        try { return RoGetActivationFactory(text, iid, out result); }
        finally { WindowsDeleteString(text); }
    }

    private static ComObject Factory(string name, Guid iid)
    {
        Check(GetFactory(name, iid, out var result));
        return new(result);
    }

    internal static bool Supported(bool strict = false)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 18362)) return false;
        int hr = RoInitialize(1);
        if (hr < 0 && hr != unchecked((int)0x80010106)) // Caller may already be STA.
        {
            if (strict) Check(hr);
            return false;
        }
        try
        {
            // Optional WGC discovery must not block camera and microphone enumeration.
            int status = GetFactory("Windows.Graphics.Capture.GraphicsCaptureSession",
                new("2224A540-5974-49AA-B232-0882536F4CB5"), out var result);
            if (strict) Check(status);
            if (status < 0) return false;
            using var factory = new ComObject(result);
            byte supported;
            status = ((delegate* unmanaged[Stdcall]<nint, byte*, int>)Slot(factory.Pointer, 6))(factory.Pointer, &supported);
            if (strict) Check(status);
            return status >= 0 && supported != 0;
        }
        finally { if (hr >= 0) RoUninitialize(); }
    }

    internal static nint CreateItem(nint handle, bool window)
    {
        using var factory = Factory("Windows.Graphics.Capture.GraphicsCaptureItem",
            new("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356"));
        Guid iid = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
        nint item;
        // IGraphicsCaptureItemInterop derives from IUnknown, not IInspectable.
        Check(((delegate* unmanaged[Stdcall]<nint, nint, Guid*, nint*, int>)Slot(factory.Pointer, window ? 3 : 4))
            (factory.Pointer, handle, &iid, &item));
        return item;
    }

    internal static Size GetSize(nint instance, int slot)
    {
        Size result;
        Check(((delegate* unmanaged[Stdcall]<nint, Size*, int>)Slot(instance, slot))(instance, &result));
        if (result.Width is < 1 or > 16384 || result.Height is < 1 or > 16384)
            throw new IOException("Invalid Windows Graphics Capture dimensions.");
        return result;
    }

    internal static nint CreatePool(nint device, Size size)
    {
        using var factory = Factory("Windows.Graphics.Capture.Direct3D11CaptureFramePool",
            new("589B103F-6BBC-5DF5-A991-02E28B3B66D5"));
        nint pool;
        // CreateFreeThreaded works on the capture worker without a UI dispatcher.
        Check(((delegate* unmanaged[Stdcall]<nint, nint, int, int, Size, nint*, int>)Slot(factory.Pointer, 6))
            (factory.Pointer, device, Bgra8, Buffers, size, &pool));
        return pool;
    }

    internal static void Recreate(nint pool, nint device, Size size) =>
        Check(((delegate* unmanaged[Stdcall]<nint, nint, int, int, Size, int>)Slot(pool, 6))
            (pool, device, Bgra8, Buffers, size));

    internal static nint CreateSession(nint pool, nint item)
    {
        nint session;
        Check(((delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)Slot(pool, 10))(pool, item, &session));
        return session;
    }

    internal static void Start(nint session) =>
        Check(((delegate* unmanaged[Stdcall]<nint, int>)Slot(session, 6))(session));

    internal static nint GetObject(nint instance, int slot)
    {
        nint result;
        Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(instance, slot))(instance, &result));
        return result;
    }

    internal static void Close(nint instance)
    {
        if (instance == 0) return;
        Guid iid = new("30D5A829-7FA4-4026-83BB-D75BAE4EA99E"); // IClosable
        if (Marshal.QueryInterface(instance, in iid, out var closable) >= 0)
        {
            _ = ((delegate* unmanaged[Stdcall]<nint, int>)Slot(closable, 6))(closable);
            Release(closable);
        }
        Release(instance);
    }

    [GeneratedComInterface, Guid("E9C610C0-A68C-5BD9-8021-8589346EEEE2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal partial interface IClosed
    {
        [PreserveSig] int Invoke(nint sender, nint args);
    }

    [GeneratedComClass]
    internal sealed partial class Closed : IClosed
    {
        internal volatile bool Stopped;
        public int Invoke(nint sender, nint args) { Stopped = true; return 0; }
    }

    internal static long Subscribe(nint item, Closed handler)
    {
        using var callback = new ComObject((nint)ComInterfaceMarshaller<IClosed>.ConvertToUnmanaged(handler));
        long token;
        Check(((delegate* unmanaged[Stdcall]<nint, nint, long*, int>)Slot(item, 8))(item, callback.Pointer, &token));
        return token;
    }

    internal static void Unsubscribe(nint item, long token) =>
        _ = ((delegate* unmanaged[Stdcall]<nint, long, int>)Slot(item, 9))(item, token);
}
