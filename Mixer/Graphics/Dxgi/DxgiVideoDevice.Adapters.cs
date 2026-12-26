using HaishinKit.Interop.Windows;
using System.Runtime.InteropServices;
using static HaishinKit.Interop.Windows.ComInterop;

namespace HaishinKit.Mixer.Graphics;

public sealed unsafe partial class DxgiVideoDevice
{
    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(in Guid iid, out nint factory);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(ref AdapterName name);

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct AdapterName
    {
        public uint Type, Size;
        public ulong Luid;
        public uint Id;
        public fixed char Path[128];
    }

    private static string AdapterId(ulong luid)
    {
        // The adapter's interface path survives reboot, unlike a DXGI LUID.
        // Headless adapters may not be visible to DisplayConfig.
        var query = new AdapterName { Type = 4, Size = (uint)sizeof(AdapterName), Luid = luid };
        if (DisplayConfigGetDeviceInfo(ref query) == 0 && query.Path[0] != 0)
            return "dxgi:" + new string(query.Path).ToLowerInvariant();
        return $"dxgi:luid:{luid:x16}";
    }

    internal static List<GpuDeviceBinding> EnumerateAdapters()
    {
        List<GpuDeviceBinding> devices = [];
        using var unused = FindAdapter(null, devices);
        return devices;
    }

    private static ComObject? FindAdapter(GpuDeviceBinding? selection, List<GpuDeviceBinding>? devices = null)
    {
        if (selection is null && devices is null) return null;
        Guid factoryInterface = new("770aae78-f26f-4dba-a829-253c83d1b387");
        CheckResourceCreation(CreateDXGIFactory1(factoryInterface, out var pointer));
        using var factory = new ComObject(pointer);
        var enumerate = (delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Slot(pointer, 12); // EnumAdapters1
        for (uint index = 0; ; index++)
        {
            nint current;
            int result = enumerate(pointer, index, &current);
            if (result == unchecked((int)0x887a0002)) break; // DXGI_ERROR_NOT_FOUND
            Check(result);
            using var adapter = new ComObject(current);
            AdapterDescription description;
            Check(((delegate* unmanaged[Stdcall]<nint, AdapterDescription*, int>)Slot(current, 10))(current, &description));
            if ((description.Flags & 2) != 0) continue; // DXGI_ADAPTER_FLAG_SOFTWARE
            if (selection == null)
            {
                devices!.Add(new(new(AdapterId(description.Luid), new string(description.Name)), description.Luid));
            }
            else if (selection.NativeId == description.Luid)
            {
                Marshal.AddRef(current);
                return new ComObject(current);
            }
        }
        if (selection != null) throw new NotSupportedException("Selected DXGI adapter is no longer available.");
        return null;
    }
}
