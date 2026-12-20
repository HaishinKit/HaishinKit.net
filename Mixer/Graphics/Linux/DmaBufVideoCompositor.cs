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
    readonly int limit;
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
    MemoryHandle[] pins = [];
    readonly int width, height;
    public VideoLayerFormat Format { get; }

    /// <summary>Checks for a native composition path and output pool. Does not test caller-owned DMA-BUF imports.</summary>
    public static bool IsSupported(int width, int height) => ProbeLayerLimit(width, height) != 0;

    internal static int ProbeLayerLimit(int width, int height, DmaBufFrame? input = null,
        VideoLayerFormat format = VideoLayerFormat.Nv12Bt601, bool compute = false)
    {
        if (!OperatingSystem.IsLinux() || !ValidCanvas(width, height)) return 0;
        try
        {
            using var compositor = new DmaBufVideoCompositor(width, height, format);
            if (compute && (!compositor.SupportsCompute || input == null)) return 0;
            if (input != null)
            {
                var layer = new GpuVideoLayer(input, 0, 0, width, height);
                var overlay = layer;
                if (compute)
                {
                    var alpha = new byte[width * height];
                    alpha.AsSpan().Fill(128);
                    overlay = layer with { Alpha = alpha, CornerRadius = 8 };
                }
                using var result = compositor.TryCompose([layer, overlay]);
                if (result == null) return 0;
            }
            return compositor.limit;
        }
        catch (NotSupportedException) { return 0; }
    }

    static bool ValidCanvas(int w, int h) =>
        w is >= 2 and <= 8192 && h is >= 2 and <= 8192 && ((w | h) & 1) == 0;

    public DmaBufVideoCompositor(int width, int height) : this(width, height, VideoLayerFormat.Nv12Bt601) { }

    /// <summary>P010 uses verified 10-bit VPP for opaque copies and native compute for mixed scenes.</summary>
    public DmaBufVideoCompositor(int width, int height, VideoLayerFormat format)
        : this(width, height, format, true) { }

    internal DmaBufVideoCompositor(int width, int height, VideoLayerFormat format, bool allowVulkan)
    {
#if HAISHINKIT_VULKAN
        this.allowVulkan = allowVulkan;
#endif
        if (!ValidCanvas(width, height)) throw new ArgumentException("Expected even dimensions in the range 2–8192.");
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
            try { limit = Math.Clamp(hk_va_vpp_max_layers(), 1, MaximumLayers); }
            catch (EntryPointNotFoundException) { limit = 16; } // Single-pass bridges.
            return;
        }
        if (SupportsCompute)
        {
            limit = MaximumLayers;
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

    public static bool CanCompose(int width, int height, ReadOnlySpan<GpuVideoLayer> layers, VideoLayerFormat format)
    {
        if (!ValidCanvas(width, height) || layers.Length is < 1 or > MaximumLayers ||
            format is not (VideoLayerFormat.Nv12Bt601 or VideoLayerFormat.P010HlgBt2020)) return false;
        bool hlg = format == VideoLayerFormat.P010HlgBt2020;
        foreach (ref readonly var layer in layers)
        {
            if (layer.Frame is not DmaBufFrame dma || dma.Image.IsClosed || !layer.IsValid(hlg) ||
                layer.X is < -8192 or > 8192 || layer.Y is < -8192 or > 8192 ||
                layer.DrawWidth > 8192 || layer.DrawHeight > 8192 ||
                layer.MaskWidth > 8192 || layer.MaskHeight > 8192) return false;
        }
        return true;
    }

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
        catch (Exception error) when (error is Silk.NET.Core.Loader.SymbolLoadingException or TypeInitializationException ||
            GpuVideoCapabilities.Recoverable(error)) { }
        finally { candidate?.Dispose(); }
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
        if (layers.Length > limit || !CanCompose(width, height, layers, Format)) return null;
        // Match the CPU, D3D11 and Metal paths. Hidden layers must not cause an
        // opaque foreground to lose saturated P010 values in an RGB round trip.
        if (Format == VideoLayerFormat.P010HlgBt2020 &&
            layers[^1] is { Frame: DmaBufFrame foreground, Format: VideoLayerFormat.P010HlgBt2020,
                X: 0, Y: 0, Opacity: 255, HasMask: false } top &&
            foreground.Width == width && foreground.Height == height &&
            top.DrawWidth == width && top.DrawHeight == height)
            return foreground.Retain();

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
            catch (Exception error) when (error is Silk.NET.Core.Loader.SymbolLoadingException ||
                GpuVideoCapabilities.Recoverable(error)) { }
        }
#endif
        return null;
    }

    DmaBufFrame? TryVa(ReadOnlySpan<GpuVideoLayer> layers, bool useCompute)
    {
        if (useCompute && pins.Length < layers.Length) Array.Resize(ref pins, layers.Length);
        var parameters = stackalloc ComputeLayer[useCompute ? layers.Length : 0];
        var images = stackalloc nint[layers.Length];
        var rects = stackalloc int[layers.Length * 5];
        int held = 0;
        try
        {
            foreach (ref readonly var layer in layers)
            {
                var dma = (DmaBufFrame)layer.Frame;
                int* rect = rects + held * 5;
                rect[0] = layer.X; rect[1] = layer.Y;
                rect[2] = layer.DrawWidth; rect[3] = layer.DrawHeight;
                rect[4] = layer.Opacity;

                int index = held;
                images[index] = hk_va_surface_retain(dma.Image);
                held++;
                if (useCompute)
                {
                    if (!layer.Alpha.IsEmpty)
                    {
                        pins[index] = layer.Alpha.Pin();
                        if (pins[index].Pointer == null) return null;
                    }
                    parameters[index] = new ComputeLayer
                    {
                        Alpha = (byte*)pins[index].Pointer, AlphaSize = layer.Alpha.Length,
                        Format = layer.Format, Radius = layer.EffectiveRadius,
                        MaskWidth = layer.MaskWidth, MaskHeight = layer.MaskHeight
                    };
                }
            }
            var image = useCompute
                ? hk_va_compute_compose(compute!, held, images, rects, parameters, out var layout)
                : hk_va_vpp_compose(context, held, images, rects, out layout);
            if (DmaBufFrame.Validate(image, layout, out var uvObject) && layout.Width == width &&
                layout.Height == height && layout.Format == Format) return new DmaBufFrame(image, layout, uvObject);
            VaapiDevice.Report("VA-API could not import, compose or export this scene.");
            image.Dispose();
            return null;
        }
        finally
        {
            for (int i = 0; i < held; i++)
            {
                hk_va_surface_release(images[i]);
                if (useCompute) pins[i].Dispose();
            }
        }
    }

    public void Dispose()
    {
#if HAISHINKIT_VULKAN
        vulkan?.Dispose();
#endif
        compute?.Dispose();
        context.Dispose();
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
