using System.Runtime.InteropServices;
#if !WINDOWS
using HaishinKit.Codecs.Linux;
#endif

namespace HaishinKit.Mixer.Graphics;

/// <summary>A device usable for selection. The opaque Id can be saved and revalidated at startup.</summary>
public readonly record struct GpuVideoDevice(string Id, string Name);

internal sealed record GpuDeviceBinding(GpuVideoDevice Device, ulong NativeId = 0, string? RenderNode = null)
{
    public string? PciBusId { get; init; }
}

/// <summary>Process-wide startup preference for D3D11, Metal surfaces, VideoToolbox, VA-API,
/// CUDA codecs and Vulkan Video. Vulkan composition follows the selection on
/// Windows, Linux and macOS with KosmicKrisp.</summary>
public static class GpuVideoDevices
{
    static readonly object Gate = new();
    static GpuDeviceBinding? selected;
    static bool frozen;

    /// <summary>Connected hardware, independent of codec support or access rights. Enumeration
    /// does not initialize the mixer. A missing native bridge yields an empty list.</summary>
    public static IReadOnlyList<GpuVideoDevice> Enumerate() =>
        GetBindings().Select(binding => binding.Device).ToArray();

    /// <summary>Explicit preference or null for automatic selection, including HAISHINKIT_VAAPI_DEVICE.</summary>
    public static string? SelectedId
    {
        get { lock (Gate) return selected?.Device.Id; }
    }

    /// <summary>Call before any GPU probing or initialization. Null or empty restores the default.
    /// A missing ID or a change after first use returns false and preserves the previous setting.</summary>
    public static bool TrySelect(string? id)
    {
        if (id == "") id = null;
        lock (Gate)
        {
            if (selected?.Device.Id == id) return true;
            if (frozen) return false;

            GpuDeviceBinding? next = null;
            if (id != null)
            {
                next = GetBindings().FirstOrDefault(binding => binding.Device.Id == id);
                if (next == null) return false;
            }
#if !WINDOWS
            if (OperatingSystem.IsMacOS() && !AppleVideoFrame.TrySelectMetalDevice(next?.NativeId ?? 0))
                return false;
#endif
            selected = next;
            return true;
        }
    }

    internal static GpuDeviceBinding? Bind()
    {
        lock (Gate)
        {
            frozen = true;
            return selected;
        }
    }

    // An old bridge can still open the default device. An explicit selection
    // must be positively identified before any CUDA-backed probe or session.
    static readonly Lazy<bool> cuda = new(() =>
    {
        var binding = Bind();
        if (binding == null) return true;
        if (binding.NativeId == 0 && binding.PciBusId == null) return false;
        try { return SelectCuda(binding.NativeId, binding.PciBusId) == 0; }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException
            or BadImageFormatException) { return false; }
    });

    internal static bool ConfigureCuda() => cuda.Value;

    [DllImport("hkvideo_hw", EntryPoint = "hk_cuda_select_adapter")]
    static extern int SelectCuda(ulong luid, [MarshalAs(UnmanagedType.LPUTF8Str)] string? pci);

    // Vulkan Video bridges use the same platform identity as the compositor.
    // Zero preserves automatic ranking and compatibility with older binaries.
    internal static ulong BindVulkanVideo()
    {
        var binding = Bind();
        if (binding == null) return 0;
#if WINDOWS
        if (binding.NativeId != 0) return binding.NativeId;
#else
        int minor = binding.RenderNode == null ? -1 : VaapiDevice.NodeNumber(binding.RenderNode);
        if (minor >= 128) return (ulong)minor;
#endif
        throw new IOException("The selected GPU has no Vulkan Video adapter identity.");
    }

    static List<GpuDeviceBinding> GetBindings()
    {
        try
        {
#if WINDOWS
            if (OperatingSystem.IsWindows()) return DxgiVideoDevice.EnumerateAdapters();
#else
            if (OperatingSystem.IsMacOS()) return AppleVideoFrame.EnumerateMetalDevices();
            if (OperatingSystem.IsLinux()) return VaapiDevice.EnumerateDevices();
#endif
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException
            or BadImageFormatException or COMException or UnauthorizedAccessException) { }
        return [];
    }
}
