using System.Runtime.InteropServices;

// Open the borrowed legacy handle like an independent D3D11 host. The staging
// readback is a test oracle only and is never part of the preview renderer.
internal static unsafe class Consumer
{
    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDevice(nint adapter, uint driver, nint software, uint flags,
        nint levels, uint count, uint sdk, out nint device, out uint level, out nint context);

    static void* Slot(nint obj, int index) => (*(void***)obj)[index];
    static void Release(nint obj)
    {
        if (obj != 0) ((delegate* unmanaged[Stdcall]<nint, uint>)Slot(obj, 2))(obj);
    }

    [UnmanagedCallersOnly(EntryPoint = "preview_check")]
    static uint Check(nint handle)
    {
        nint device = 0, context = 0, image = 0, staging = 0;
        try
        {
            if (D3D11CreateDevice(0, 1, 0, 0x20, 0, 0, 7, out device, out _, out context) < 0) return 0;
            Guid iid = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
            if (((delegate* unmanaged[Stdcall]<nint, nint, Guid*, nint*, int>)Slot(device, 28))(
                device, handle, &iid, &image) < 0) return 0;
            uint* desc = stackalloc uint[11];
            ((delegate* unmanaged[Stdcall]<nint, uint*, void>)Slot(image, 10))(image, desc);
            if (desc[0] != 640 || desc[1] != 360 || desc[4] != 87) return 0;
            desc[7] = 3;
            desc[8] = desc[10] = 0;
            desc[9] = 0x20000;
            if (((delegate* unmanaged[Stdcall]<nint, uint*, nint, nint*, int>)Slot(device, 5))(
                device, desc, 0, &staging) < 0) return 0;
            ((delegate* unmanaged[Stdcall]<nint, nint, nint, void>)Slot(context, 47))(context, staging, image);
            Mapped mapped;
            if (((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, Mapped*, int>)Slot(context, 14))(
                context, staging, 0, 1, 0, &mapped) < 0) return 0;
            try
            {
                uint pixel = *(uint*)mapped.Data;
                for (int y = 0; y < 360; y++)
                    if (new ReadOnlySpan<uint>(mapped.Data + y * mapped.Pitch, 640).ContainsAnyExcept(pixel)) return 0;
                return pixel;
            }
            finally { ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)Slot(context, 15))(context, staging, 0); }
        }
        catch { return 0; }
        finally { Release(staging); Release(image); Release(context); Release(device); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Mapped { public byte* Data; public uint Pitch, Depth; }
}
