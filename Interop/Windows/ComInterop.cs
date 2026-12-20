using System.Runtime.InteropServices;

namespace HaishinKit.Interop.Windows;

internal static unsafe class ComInterop
{
    [DllImport("ole32.dll")] internal static extern int CoInitializeEx(nint reserved, uint mode);
    [DllImport("ole32.dll")] internal static extern void CoUninitialize();
    [DllImport("ole32.dll")] internal static extern int CoCreateInstance(in Guid clsid, nint outer, uint context, in Guid iid, out nint instance);

    internal static void Check(int hr)
    {
        if (hr < 0)
            Marshal.ThrowExceptionForHR(hr, new IntPtr(-1));
    }

    internal static void* Slot(nint instance, int slot) => (*(void***)instance)[slot];

    internal static void Release(nint instance)
    {
        if (instance != 0)
            ((delegate* unmanaged[Stdcall]<nint, uint>)Slot(instance, 2))(instance);
    }

    internal static ComObject Query(nint instance, Guid iid)
    {
        nint result;
        Check(((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Slot(instance, 0))(instance, &iid, &result));
        return new ComObject(result);
    }
}
