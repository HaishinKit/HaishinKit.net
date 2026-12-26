using HaishinKit.Mixer.Graphics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace HaishinKit.Codecs.Linux;

/// <summary>VA-API render node shared by decoding, processing, DMA-BUF import and encoding.
/// Set HAISHINKIT_VAAPI_DEVICE before first use. The selection is fixed for the process lifetime.</summary>
public static class VaapiDevice
{
    const string Prefix = "/dev/dri/renderD";
    public const string DefaultRenderNode = Prefix + "128";
    // Listing devices must not commit the process to a particular render node.
    static string ResolveNode(GpuDeviceBinding? preference) => preference?.RenderNode ??
        (Environment.GetEnvironmentVariable("HAISHINKIT_VAAPI_DEVICE") is { Length: > 0 } value ? value : DefaultRenderNode);
    static readonly Lazy<string> renderNode = new(() => ResolveNode(GpuVideoDevices.Bind()));
    public static string RenderNode => renderNode.Value;
    internal static bool IsBound => renderNode.IsValueCreated;
    internal static string PreferredNode => IsBound ? RenderNode : ResolveNode(GpuVideoDevices.Preference);

    internal static List<GpuDeviceBinding> EnumerateDevices()
    {
        List<GpuDeviceBinding> devices = [];
        foreach (string path in ReadRenderNodes())
        {
            string node = Path.GetFileName(path);
            string hardware = "/sys/class/drm/" + node + "/device";
            string id = node, name = node;
            string? pciBusId = null;
            try
            {
                // PCI location stays stable when render node enumeration order changes.
                if (Directory.ResolveLinkTarget(hardware, true) is { } device)
                {
                    id = device.FullName;
                    // CUDA resolves the PCI address (domain:bus:device.function)
                    // independently of the order of the DRM nodes.
                    if (device.Name is { Length: 12 } address && address[4] == ':' &&
                        address[7] == ':' && address[10] == '.') pciBusId = address;
                    name = $"{device.Name} ({node})";
                    string? driver = Directory.ResolveLinkTarget(hardware + "/driver", true)?.Name;
                    if (driver != null) name = $"{driver} {name}";
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            devices.Add(new(new("drm:" + id, name), RenderNode: path) { PciBusId = pciBusId });
        }
        return devices;
    }

    /// <summary>Returns device paths. Access rights and codec support still require a real probe.</summary>
    public static string[] EnumerateRenderNodes()
    {
        try { return ReadRenderNodes(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    static string[] ReadRenderNodes()
    {
        if (!OperatingSystem.IsLinux()) return [];
        try
        {
            return Directory.GetFiles("/dev/dri", "renderD*").Where(path => NodeNumber(path) >= 0)
                .OrderBy(NodeNumber).ToArray();
        }
        catch (DirectoryNotFoundException) { return []; }
    }

    internal static int NodeNumber(string path) =>
        path.StartsWith(Prefix, StringComparison.Ordinal) && path.Length > Prefix.Length &&
        path[Prefix.Length] != '0' && int.TryParse(path.AsSpan(Prefix.Length), NumberStyles.None,
            CultureInfo.InvariantCulture, out int id) && id >= 128 && path == Prefix + id.ToString(CultureInfo.InvariantCulture)
            ? id : -1;

    static string? failure;
    /// <summary>Most recent VA-API device or surface failure across workers, including capability probes.</summary>
    public static string? LastFailure => Volatile.Read(ref failure);
    internal static void Report(string message) => Volatile.Write(ref failure, message);
    internal static NotSupportedException Unavailable(string message)
    {
        Report(message);
        return new NotSupportedException(message);
    }

    static readonly Lazy<bool> bridge = new(() => Select(false));
    static readonly Lazy<bool> direct = new(() => Select(true));
    internal static bool SupportsPlaneObjects => bridge.Value;
    internal static void Configure() => _ = bridge.Value;
    internal static void ConfigureDirect() => _ = direct.Value;

    static bool Select(bool legacyEncoder)
    {
        int number = NodeNumber(RenderNode);
        if (number < 0) throw Unavailable("HAISHINKIT_VAAPI_DEVICE must be a DRM render node such as " + DefaultRenderNode);
        try
        {
            if ((legacyEncoder ? SelectDirect(number) : SelectBridge(number)) == 0) return true;
            throw Unavailable($"VA-API is already bound to another device and cannot select {RenderNode}.");
        }
        catch (EntryPointNotFoundException) when (number == 128)
        {
            return false; // Original bridges are fixed to renderD128 and only export one DRM object.
        }
        catch (Exception e) when (e is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            string library = legacyEncoder ? "hkvideo_hw" : "hkvaapi";
            string reason = $"Selecting {RenderNode} requires a compatible {library} bridge.";
            Report(reason);
            throw new NotSupportedException(reason, e);
        }
    }

    [DllImport("hkvaapi", EntryPoint = "hk_va_select_render_node")] static extern int SelectBridge(int number);
    [DllImport("hkvideo_hw", EntryPoint = "hk_va_select_render_node")] static extern int SelectDirect(int number);
}
