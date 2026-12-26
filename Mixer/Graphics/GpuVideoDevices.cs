using HaishinKit.Codecs;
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
    internal bool HasCudaIdentity => NativeId != 0 || PciBusId != null;
}

/// <summary>Process-wide startup preference for D3D11, Metal surfaces, VideoToolbox, VA-API,
/// CUDA codecs and Vulkan Video. Vulkan composition follows the selection on
/// Windows, Linux and macOS with KosmicKrisp.</summary>
public static class GpuVideoDevices
{
    static readonly object Gate = new();
    static GpuDeviceBinding? selected;
    static volatile bool frozen;

    /// <summary>Connected hardware, independent of codec support or access rights. Enumeration
    /// does not initialize the mixer. A missing native bridge yields an empty list.</summary>
    public static IReadOnlyList<GpuVideoDevice> Enumerate() => Enumerate(out _);

    /// <summary>Enumerates without binding a device. An empty list includes a diagnostic for this call.</summary>
    public static IReadOnlyList<GpuVideoDevice> Enumerate(out GpuVideoDiagnostic? failure) =>
        GetBindings(out failure).Select(binding => binding.Device).ToArray();

    internal static GpuDeviceBinding? Preference
    {
        get { lock (Gate) return selected; }
    }

    /// <summary>Explicit preference or null for automatic selection, including HAISHINKIT_VAAPI_DEVICE.</summary>
    public static string? SelectedId => Preference?.Device.Id;

    /// <summary>Call before any GPU probing or initialization. Null or empty restores the default.
    /// A missing ID or a change after first use returns false and preserves the previous setting.</summary>
    public static bool TrySelect(string? id) => TrySelect(id, out _);

    /// <summary>Sets the startup preference without opening a device. Failure preserves the previous
    /// preference and reports the requested ID. Repeating the current preference always succeeds.</summary>
    public static bool TrySelect(string? id, out GpuVideoDiagnostic? failure)
    {
        failure = Select(id, bind: false);
        return failure == null;
    }

    /// <summary>Atomically selects and locks a preference, then tests NV12 handoff. Call on a worker.
    /// Null or empty requests automatic selection. Use GpuVideoCapabilities.Probe to keep a prior selection.</summary>
    /// <remarks>Invalid dimensions and selection failures do not lock the preference. Once initialization
    /// starts, the preference stays locked even on failure. The probe owns its temporary resources.
    /// Inspect Storage and the per-stage diagnostics for partial support.</remarks>
    public static GpuVideoCapabilities SelectAndProbe(string? id, int width, int height,
        out IReadOnlyList<GpuVideoDiagnostic> diagnostics)
    {
        if (!GpuVideoCapabilities.ValidateProbe(width, height, id == "" ? null : id, out diagnostics)) return default;
        if (Select(id, bind: true) is { } failure)
        {
            diagnostics = [failure];
            return default;
        }
        return GpuVideoCapabilities.ProbeValidated(width, height, out diagnostics);
    }

    static GpuVideoDiagnostic? Select(string? id, bool bind)
    {
        if (id == "") id = null;
        lock (Gate)
        {
            if (selected?.Device.Id != id)
            {
                if (frozen)
                    return new(GpuVideoStage.Selection, GpuVideoFailure.SelectionLocked,
                        "The GPU preference cannot change after first use.", id);
                GpuDeviceBinding? next = null;
                if (id != null)
                {
                    next = GetBindings(out var failure, id).FirstOrDefault(binding => binding.Device.Id == id);
                    if (next == null)
                        return failure ?? new(GpuVideoStage.Selection, GpuVideoFailure.DeviceNotFound,
                            "The requested GPU was not found.", id);
                }
#if !WINDOWS
                if (NativeVideoRoutes.Current.Storage == VideoSurfaceStorage.IOSurface)
                {
                    try
                    {
                        if (!AppleVideoFrame.TrySelectMetalDevice(next?.NativeId ?? 0))
                            return new(GpuVideoStage.Selection, GpuVideoFailure.InitializationFailed,
                                "The Metal bridge rejected the requested GPU.", id);
                    }
                    catch (Exception error) when (GpuVideoCapabilities.Recoverable(error))
                    {
                        return GpuVideoDiagnostic.From(GpuVideoStage.Selection, error, id);
                    }
                }
#endif
                selected = next;
            }
            if (bind) frozen = true;
            return null;
        }
    }

    internal static GpuDeviceBinding? Bind()
    {
        // Once published, the immutable binding is safe to read on codec and render workers.
        if (frozen) return selected;
        lock (Gate)
        {
            frozen = true;
            return selected;
        }
    }

    // Old bridges may open the default device. Explicit selection requires a positive
    // match. Keep the cause for strict encoder/decoder creation and non-throwing probes.
    static readonly Lazy<Exception?> cuda = new(() =>
    {
        var binding = Bind();
        if (binding == null) return null;
        if (!binding.HasCudaIdentity)
            return new NotSupportedException("The selected GPU has no CUDA adapter identity.");
        try
        {
            return SelectCuda(binding.NativeId, binding.PciBusId) == 0 ? null :
                new NotSupportedException("The CUDA bridge rejected the selected GPU.");
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException
            or BadImageFormatException) { return ex; }
    });

    internal static Exception? CudaBindingError => cuda.Value;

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

    static List<GpuDeviceBinding> GetBindings(out GpuVideoDiagnostic? failure, string? id = null)
    {
        try
        {
            var devices = NativeVideoRoutes.Current.Storage switch
            {
#if WINDOWS
                VideoSurfaceStorage.DxgiTexture => DxgiVideoDevice.EnumerateAdapters(),
#else
                VideoSurfaceStorage.IOSurface => AppleVideoFrame.EnumerateMetalDevices(),
                VideoSurfaceStorage.DmaBuf => VaapiDevice.EnumerateDevices(),
#endif
                _ => throw new PlatformNotSupportedException("This target has no native GPU device provider.")
            };
            failure = devices.Count == 0 ? new(GpuVideoStage.Enumeration, GpuVideoFailure.NoDevices,
                "No selectable GPU device was found.", id) : null;
            return devices;
        }
        catch (Exception error) when (GpuVideoCapabilities.Recoverable(error))
        {
            failure = GpuVideoDiagnostic.From(GpuVideoStage.Enumeration, error, id);
            return [];
        }
    }
}
