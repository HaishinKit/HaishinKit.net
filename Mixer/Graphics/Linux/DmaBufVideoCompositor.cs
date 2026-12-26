#if !WINDOWS
using System.Buffers;
using HaishinKit.Codecs.Linux;
using System.Runtime.InteropServices;
using HaishinKit.Mixer.Video;
using Microsoft.Win32.SafeHandles;

namespace HaishinKit.Mixer.Graphics;

/// <summary>Mixes DMA-BUF images via VA-API VPP, OpenCL VA sharing or Vulkan DRM modifier import.</summary>
/// <remarks>Use on one render worker. Output frames are independent of the input layers and
/// compositor lifetime. Device support for a particular modifier or scene is tested on submission.</remarks>
public sealed unsafe class DmaBufVideoCompositor : IDisposable
{
    /// <summary>Maximum scene size with the current bridge. Individual VPP passes are smaller.</summary>
    public const int MaximumLayers = 128;
    internal int LayerLimit { get; }
    readonly Context context;
    ComputeContext? compute;
    bool checkedCompute;
#if HAISHINKIT_VULKAN
    readonly bool allowVulkan;
    VulkanVideoCompositor? vulkan;
    bool checkedVulkan;
#endif
    /// <summary>True when the latest TryCompose call used Vulkan on the selected VA render node.</summary>
    public bool UsedVulkan { get; private set; }
    MemoryHandle[] pinBuffer = [];
    readonly int width, height;
    public VideoLayerFormat Format { get; }

    /// <summary>Checks for a native composition path and output pool. Does not test caller-owned DMA-BUF imports.</summary>
    public static bool IsSupported(int width, int height)
    {
        if (!OperatingSystem.IsLinux() || !GpuVideoCapabilities.ValidCanvas(width, height)) return false;
        try
        {
            using var compositor = new DmaBufVideoCompositor(width, height);
            return compositor.LayerLimit > 0;
        }
        catch (NotSupportedException) { return false; }
    }

    public DmaBufVideoCompositor(int width, int height) : this(width, height, VideoLayerFormat.Nv12Bt601) { }

    /// <summary>P010 uses verified 10-bit VPP for opaque copies and native compute for mixed scenes.</summary>
    public DmaBufVideoCompositor(int width, int height, VideoLayerFormat format)
        : this(width, height, format, true) { }

    internal DmaBufVideoCompositor(int width, int height, VideoLayerFormat format, bool allowVulkan)
    {
#if HAISHINKIT_VULKAN
        this.allowVulkan = allowVulkan;
#endif
        if (!GpuVideoCapabilities.ValidCanvas(width, height)) throw new ArgumentException("Expected even dimensions in the range 2–8192.");
        if (format is not (VideoLayerFormat.Nv12Bt601 or VideoLayerFormat.P010HlgBt2020))
            throw new ArgumentOutOfRangeException(nameof(format));
        DmaBufFrame.RequireBridge();
        Format = format;
        this.width = width;
        this.height = height;
        try
        {
            context = format == VideoLayerFormat.P010HlgBt2020
                ? hk_va_vpp_create_hlg(width, height) : hk_va_vpp_create(width, height);
        }
        catch (EntryPointNotFoundException e)
        {
            const string reason = "VA-API composition requires an updated hkvaapi bridge.";
            VaapiDevice.Report(reason);
            throw new NotSupportedException(reason, e);
        }
        if (!context.IsInvalid)
        {
            try { LayerLimit = Math.Clamp(hk_va_vpp_max_layers(), 1, MaximumLayers); }
            catch (EntryPointNotFoundException) { LayerLimit = 16; } // Single-pass bridges.
            return;
        }
        if (SupportsCompute)
        {
            LayerLimit = MaximumLayers;
            return;
        }
        context.Dispose();
        throw VaapiDevice.Unavailable(format == VideoLayerFormat.P010HlgBt2020
            ? "VA-API could not verify a lossless 10-bit P010 composition pass."
            : "VA-API video processing is unavailable for this canvas.");
    }

    /// <summary>Checks only the input ownership, layout and placement. Import and blending
    /// support must still be checked on the actual driver by calling TryCompose.</summary>
    public static bool CanCompose(int width, int height, ReadOnlySpan<GpuVideoLayer> layers) =>
        CanCompose(width, height, layers, VideoLayerFormat.Nv12Bt601);

    public static bool CanCompose(int width, int height, ReadOnlySpan<GpuVideoLayer> layers, VideoLayerFormat format) =>
        format is VideoLayerFormat.Nv12Bt601 or VideoLayerFormat.P010HlgBt2020 &&
        GpuVideoCapabilities.CanCompose(width, height, layers,
            format == VideoLayerFormat.P010HlgBt2020, VideoSurfaceStorage.DmaBuf);

    // Prefer the existing compute sampler on capable drivers. Without
    // VA sharing, opaque P010 may still use verified VPP scaling and clipping.
    bool NeedsCompute(ReadOnlySpan<GpuVideoLayer> layers)
    {
        foreach (ref readonly var layer in layers)
        {
            if (layer.HasMask || layer.Frame.Format != Format) return true;
            if (Format == VideoLayerFormat.P010HlgBt2020 &&
                (layer.Opacity != 255 || ((layer.DrawWidth != layer.Frame.Width ||
                    layer.DrawHeight != layer.Frame.Height) && HasOpenCl()))) return true;
        }
        return false;
    }

    bool HasOpenCl()
    {
        if (!checkedCompute)
        {
            checkedCompute = true;
            try { compute = hk_va_compute_create(width, height, Format == VideoLayerFormat.P010HlgBt2020 ? 1 : 0); }
            catch (EntryPointNotFoundException) { } // Older or VPP-only bridge.
        }
        return compute is { IsInvalid: false };
    }

    /// <summary>Tests OpenCL VA sharing, then optional Vulkan on the same render node.
    /// Individual image modifiers and scene sizes can still require packed composition.</summary>
    public bool SupportsCompute
    {
        get
        {
            ObjectDisposedException.ThrowIf(context.IsClosed, this);
            if (HasOpenCl()) return true;
#if HAISHINKIT_VULKAN
            return GetVulkan() != null;
#else
            return false;
#endif
        }
    }

#if HAISHINKIT_VULKAN
    VulkanVideoCompositor? GetVulkan()
    {
        if (!allowVulkan || checkedVulkan) return vulkan;
        checkedVulkan = true;
        VulkanVideoCompositor? candidate = null;
        try
        {
            candidate = VulkanVideoCompositor.CreateDmaBuf(width, height, Format == VideoLayerFormat.P010HlgBt2020);
            if (VerifyVulkan(candidate))
            {
                vulkan = candidate;
                candidate = null;
            }
        }
        catch (Exception error) when (OptionalVulkan.Recoverable(error)) { }
        finally { OptionalVulkan.Release(ref candidate); }
        return vulkan;
    }

    // The VA and Vulkan drivers can advertise the same modifier but disagree on
    // the plane layout. Verify a masked swatch once before accepting live images.
    bool VerifyVulkan(VulkanVideoCompositor candidate)
    {
        const int side = 64, area = side * side;
        bool hlg = Format == VideoLayerFormat.P010HlgBt2020;
        var pixels = new byte[area * 3 / (hlg ? 1 : 2)];
        var alpha = new byte[area];
        for (int i = 0; i < area * 3 / 2; i++)
        {
            byte code = i < area ? (byte)144 : (i & 1) == 0 ? (byte)104 : (byte)152;
            pixels[hlg ? i * 2 + 1 : i] = code;
            if (i < area && i % side >= side / 2) alpha[i] = 255;
        }
        using var pool = new DmaBufUploader(side, side, Format);
        using var input = pool.Upload(pixels);
        using var image = candidate.ComposeDmaBuf([new(input, 0, 0, width, height) { Alpha = alpha }]);
        if (image == null) return false;
        var output = ArrayPool<byte>.Shared.Rent(image.ByteCount);
        try
        {
            if (!image.TryCopyTo(output)) return false;
            int At(int i) => output[hlg ? i * 2 + 1 : i];
            int y = width * height / 2, uv = width * height + (width - 2);
            return Math.Abs(At(y) - 16) <= 2 && Math.Abs(At(y + width - 1) - 144) <= 2 &&
                (width < 4 || (Math.Abs(At(uv) - 104) <= 2 && Math.Abs(At(uv + 1) - 152) <= 2));
        }
        finally { ArrayPool<byte>.Shared.Return(output); }
    }
#endif

    /// <summary>Returns an owned frame, or null if the caller should use its normal compositor.
    /// Uncovered areas are black. Masked and mixed-format scenes require native compute.
    /// The VPP path verifies global alpha before blending translucent layers.</summary>
    public DmaBufFrame? TryCompose(ReadOnlySpan<GpuVideoLayer> layers)
    {
        ObjectDisposedException.ThrowIf(context.IsClosed, this);
        UsedVulkan = false;
        if (layers.Length > LayerLimit || !CanCompose(width, height, layers, Format)) return null;
        if (Format == VideoLayerFormat.P010HlgBt2020 && layers[^1].IsOpaqueHlgCanvas(width, height))
            return ((DmaBufFrame)layers[^1].Frame).Retain();

        bool useCompute = context.IsInvalid || NeedsCompute(layers);
        if (useCompute && !SupportsCompute) return null;
        if (!useCompute || compute is { IsInvalid: false })
        {
            var result = TryVa(layers, useCompute);
            if (result != null) return result;
        }
#if HAISHINKIT_VULKAN
        if (GetVulkan() is { } gpu)
        {
            try
            {
                var result = gpu.ComposeDmaBuf(layers);
                UsedVulkan = result != null;
                return result;
            }
            catch (Exception error) when (OptionalVulkan.Recoverable(error))
            {
                // A rejected image may be transient. Missing loader functions are permanent.
                if (OptionalVulkan.LoaderFailure(error)) OptionalVulkan.Release(ref vulkan);
            }
        }
#endif
        return null;
    }

    DmaBufFrame? TryVa(ReadOnlySpan<GpuVideoLayer> layers, bool useCompute)
    {
        if (useCompute && pinBuffer.Length < layers.Length) Array.Resize(ref pinBuffer, layers.Length);
        var pins = new NativeCompositionLayers(layers.Length, pinBuffer);
        var parameters = stackalloc ComputeLayer[useCompute ? layers.Length : 0];
        var images = stackalloc nint[layers.Length];
        var rects = stackalloc int[layers.Length * NativeCompositionLayers.RectLength];
        int held = 0;
        try
        {
            foreach (ref readonly var layer in layers)
            {
                var dma = (DmaBufFrame)layer.Frame;
                int index = held;
                NativeCompositionLayers.WriteRect(rects + index * NativeCompositionLayers.RectLength, layer);
                images[index] = hk_va_surface_retain(dma.Image);
                held++;
                if (useCompute)
                {
                    byte* alpha = pins.PinAlpha(index, layer.Alpha);
                    if (alpha == null && !layer.Alpha.IsEmpty) return null;
                    parameters[index] = new ComputeLayer
                    {
                        Alpha = alpha, AlphaSize = layer.Alpha.Length,
                        Format = layer.Format, Radius = layer.EffectiveRadius,
                        MaskWidth = layer.MaskWidth, MaskHeight = layer.MaskHeight
                    };
                }
            }
            var image = useCompute
                ? hk_va_compute_compose(compute!, held, images, rects, parameters, out var layout)
                : hk_va_vpp_compose(context, held, images, rects, out layout);
            var frame = DmaBufFrame.TryAdopt(image, layout, Format, (width, height));
            if (frame == null) VaapiDevice.Report("VA-API could not import, compose or export this scene.");
            return frame;
        }
        finally
        {
            for (int i = 0; i < held; i++)
            {
                hk_va_surface_release(images[i]);
                if (useCompute) pins.Unpin(i);
            }
        }
    }

    public void Dispose()
    {
#if HAISHINKIT_VULKAN
        try { OptionalVulkan.Release(ref vulkan); }
        finally
#endif
        {
            try { compute?.Dispose(); }
            finally { context.Dispose(); }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ComputeLayer
    {
        public byte* Alpha;
        public int AlphaSize;
        public VideoLayerFormat Format;
        public float Radius;
        public int MaskWidth, MaskHeight;
    }

    sealed class ComputeContext() : SafeHandleZeroOrMinusOneIsInvalid(true)
    {
        protected override bool ReleaseHandle() { hk_va_compute_destroy(handle); return true; }
    }

    [DllImport("hkvaapi")] static extern ComputeContext hk_va_compute_create(int width, int height, int hlg);
    [DllImport("hkvaapi")] static extern void hk_va_compute_destroy(nint context);
    [DllImport("hkvaapi")] static extern DmaBufFrame.Handle hk_va_compute_compose(ComputeContext context, int count,
        nint* images, int* rects, ComputeLayer* parameters, out DmaBufLayout layout);

    sealed class Context() : SafeHandleZeroOrMinusOneIsInvalid(true)
    {
        protected override bool ReleaseHandle() { hk_va_vpp_destroy(handle); return true; }
    }

    [DllImport("hkvaapi")] static extern nint hk_va_surface_retain(DmaBufFrame.Handle image);
    [DllImport("hkvaapi")] static extern void hk_va_surface_release(nint image);
    [DllImport("hkvaapi")] static extern int hk_va_vpp_max_layers();
    [DllImport("hkvaapi")] static extern Context hk_va_vpp_create(int width, int height);
    [DllImport("hkvaapi")] static extern Context hk_va_vpp_create_hlg(int width, int height);
    [DllImport("hkvaapi")] static extern void hk_va_vpp_destroy(nint context);
    [DllImport("hkvaapi")] static extern DmaBufFrame.Handle hk_va_vpp_compose(Context context, int count,
        nint* images, int* rects, out DmaBufLayout layout);
}
#endif
