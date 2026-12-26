#if !WINDOWS
using System.Runtime.InteropServices;
using HaishinKit.Mixer.Video;
using Microsoft.Win32.SafeHandles;

namespace HaishinKit.Mixer.Graphics;

/// <summary>An immutable IOSurface-backed CVPixelBuffer. Each reference owns one retain.</summary>
public sealed unsafe class AppleVideoFrame : GpuVideoFrame
{
    private const string Library = "hkvt";
    [DllImport(Library, EntryPoint = "hk_vt_metal_device_info")]
    private static extern ulong MetalDevice(int index, byte* name, byte* path, int capacity);
    [DllImport(Library, EntryPoint = "hk_vt_select_metal_device")]
    private static extern int SelectMetalDevice(ulong id);

    internal static List<GpuDeviceBinding> EnumerateMetalDevices()
    {
        List<GpuDeviceBinding> devices = [];
        byte* name = stackalloc byte[512];
        byte* path = stackalloc byte[512];
        for (int index = 0; ; index++)
        {
            ulong id = MetalDevice(index, name, path, 512);
            if (id == 0) return devices;
            devices.Add(new(new("metal:" + Marshal.PtrToStringUTF8((nint)path), Marshal.PtrToStringUTF8((nint)name)!), id));
        }
    }

    internal static bool TrySelectMetalDevice(ulong id) => SelectMetalDevice(id) != 0;

    internal SafeHandle Image { get; }
    private static readonly Lazy<Exception?> initialization = new(() =>
    {
        if (!OperatingSystem.IsMacOS()) return new PlatformNotSupportedException("Metal requires macOS.");
        GpuVideoDevices.Bind();
        try { return IsSupportedNative() != 0 ? null : new InvalidOperationException("Metal could not initialize the surface mixer."); }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        { return e; }
    });

    internal static Exception? InitializationError => initialization.Value;

    // Asking the native surface mixer to initialize here would lock the Metal preference.
    internal static bool HasPlaybackSupport(NativeBridgeProbe bridge) =>
        (!initialization.IsValueCreated || IsSupported) && bridge.HasExports(
            "hk_vt_surface_supported", "hk_vt_surface_retain", "hk_vt_surface_release", "hk_vt_surface_read");

    /// <summary>Requires the surface bridge and a Metal compute device. Query on a worker thread.</summary>
    public static bool IsSupported => InitializationError == null;

    private static readonly Lazy<GpuVideoDiagnostic?> scenes = new(() =>
    {
        if (InitializationError is { } error)
            return GpuVideoDiagnostic.From(GpuVideoStage.Initialization, error, GpuVideoDevices.SelectedId);
        Exception failure;
        try
        {
            if (ScenesSupportedNative() != 0) return null;
            failure = new NotSupportedException("Metal scene composition is unavailable.");
        }
        catch (EntryPointNotFoundException missing) { failure = missing; } // Older bridges support only rectangular NV12.
        return GpuVideoDiagnostic.From(GpuVideoStage.Composition, failure, GpuVideoDevices.SelectedId);
    });

    internal static GpuVideoDiagnostic? SceneDiagnostic => scenes.Value;
    internal static bool SupportsScenes => SceneDiagnostic == null;

    internal AppleVideoFrame(nint image, int width, int height, VideoLayerFormat format)
        : base(width, height, format, VideoSurfaceStorage.IOSurface)
    {
        if (image == 0) throw new InvalidOperationException("Unable to create an IOSurface video frame.");
        Image = new PixelBufferHandle(image);
    }

    [DllImport(Library, EntryPoint = "hk_vt_surface_hlg_preview")]
    private static extern nint PreviewNative(SafeHandle source, byte* curves, int length);

    private static readonly Lazy<byte[]> PreviewCurves = new(() =>
    {
        var bytes = new byte[HlgSdrConverter.CurveBufferBytes];
        HlgSdrConverter.CopyCurves(bytes);
        return bytes;
    });

    internal AppleVideoFrame CreatePreview()
    {
        GpuVideoDevices.Bind();
        var curves = PreviewCurves.Value;
        fixed (byte* data = curves)
            return new(PreviewNative(Image, data, curves.Length), Width, Height, VideoLayerFormat.Nv12Bt601);
    }

    public override AppleVideoFrame Retain() => new(RetainNative(Image), Width, Height, Format);

    public override bool TryCopyTo(Span<byte> destination)
    {
        if (destination.Length < ByteCount) return false;
        fixed (byte* output = destination)
            return GpuVideoCounters.Readback(ReadNative(Image, output, destination.Length) != 0);
    }

    public override void Dispose() => Image.Dispose();

    private static void Validate(int width, int height, VideoLayerFormat format)
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();
        if (width is < 2 or > 8192 || height is < 2 or > 8192 || ((width | height) & 1) != 0)
            throw new ArgumentException("Expected even dimensions in 2..8192.");
        if (format is not (VideoLayerFormat.Nv12Bt601 or VideoLayerFormat.P010HlgBt2020))
            throw new NotSupportedException("Expected NV12 BT.601 or HLG P010.");
    }

    /// <summary>Copies a packed host image into a new surface. For SDR composition sRGB layers use the same NV12 sample values.</summary>
    public static AppleVideoFrame Upload(int width, int height, VideoLayerFormat format, ReadOnlySpan<byte> pixels)
    {
        if (format == VideoLayerFormat.Nv12SrgbBt601) format = VideoLayerFormat.Nv12Bt601;
        Validate(width, height, format);
        bool hlg = format == VideoLayerFormat.P010HlgBt2020;
        if (pixels.Length != width * height * 3 / (hlg ? 1 : 2)) throw new ArgumentException("Invalid frame size.", nameof(pixels));
        fixed (byte* data = pixels)
            return GpuVideoCounters.Uploaded(new AppleVideoFrame(
                UploadNative(width, height, hlg ? 1 : 0, data, pixels.Length), width, height, format));
    }

    /// <summary>Composes 1–128 even-aligned NV12 layers on Metal. Full-size opaque single layers, including P010, are retained directly.</summary>
    public static AppleVideoFrame Compose(int width, int height, ReadOnlySpan<GpuVideoLayer> layers) =>
        ComposeCore(width, height, layers, hlg: false);

    internal static AppleVideoFrame ComposeHlg(int width, int height, ReadOnlySpan<GpuVideoLayer> layers) =>
        ComposeCore(width, height, layers, hlg: true);

    private static AppleVideoFrame ComposeCore(int width, int height, ReadOnlySpan<GpuVideoLayer> layers, bool hlg)
    {
        var output = hlg ? VideoLayerFormat.P010HlgBt2020 : VideoLayerFormat.Nv12Bt601;
        Validate(width, height, output);
        if (layers.Length is < 1 or > 128) throw new ArgumentOutOfRangeException(nameof(layers));
        if (layers.Length == 1 && layers[0].Frame is AppleVideoFrame single &&
            layers[0].Format == single.Format && (!hlg || single.Format == output) && layers[0].IsOpaqueCanvas(width, height))
            return single.Retain();

        bool scene = hlg;
        foreach (ref readonly var layer in layers)
        {
            if (layer.Frame is not AppleVideoFrame frame || (!hlg && frame.Format == VideoLayerFormat.P010HlgBt2020))
                throw new NotSupportedException("Unsupported Metal input surface.");
            if (!layer.IsValid(hlg) || layer.X is < -8192 or > 8192 || layer.Y is < -8192 or > 8192)
                throw new ArgumentException("Invalid Metal layer format, mask or placement.", nameof(layers));
            Validate(layer.DrawWidth, layer.DrawHeight, frame.Format);
            if (layer.HasMask) Validate(layer.MaskWidth, layer.MaskHeight, frame.Format);
            scene |= layer.HasMask;
        }
        if (scene && SceneDiagnostic is { } failure)
            throw new NotSupportedException("The Metal bridge does not support masks or HLG composition.", failure.Error);

        if (hlg && layers[^1].IsOpaqueHlgCanvas(width, height))
            return ((AppleVideoFrame)layers[^1].Frame).Retain();

        // Preserve the five-integer ABI for unmasked SDR. The extended layout matches composeScene in Surfaces.swift.
        int stride = scene ? 10 : NativeCompositionLayers.RectLength;
        nint* images = stackalloc nint[layers.Length];
        nint* masks = stackalloc nint[layers.Length];
        int* layout = stackalloc int[layers.Length * stride];
        var pins = new NativeCompositionLayers(layers.Length);
        int retained = 0;
        try
        {
            for (int i = 0; i < layers.Length; i++)
            {
                ref readonly var layer = ref layers[i];
                images[i] = RetainNative(((AppleVideoFrame)layer.Frame).Image);
                retained++;
                int* rect = layout + i * stride;
                NativeCompositionLayers.WriteRect(rect, layer);
                if (!scene) continue;
                rect[5] = layer.MaskWidth; rect[6] = layer.MaskHeight; rect[7] = BitConverter.SingleToInt32Bits(layer.EffectiveRadius);
                rect[8] = (int)layer.Format; rect[9] = layer.Alpha.Length;
                masks[i] = (nint)pins.PinAlpha(i, layer.Alpha);
            }
            GpuVideoDevices.Bind();
            nint image = scene ? ComposeSceneNative(width, height, hlg ? 1 : 0, layers.Length, images, layout, masks)
                               : ComposeNative(width, height, layers.Length, images, layout);
            return new(image, width, height, output);
        }
        finally
        {
            for (int i = 0; i < retained; i++) ReleaseNative(images[i]);
            pins.Dispose();
        }
    }

    /// <summary>Returns a new Mach send right. Transfer a copy of the right via Mach IPC, never its task-local integer name.
    /// Keep the producer reference until the receiver acknowledges completion.</summary>
    public SafeHandle ExportMachPort()
    {
        uint port = ExportNative(Image);
        return port is 0 or uint.MaxValue ? throw new InvalidOperationException("IOSurface export failed.") : new PortHandle(port);
    }

    /// <summary>Borrows a received send right. The caller must release its right separately.
    /// Only accept immutable images and format metadata from a trusted peer.</summary>
    public static AppleVideoFrame ImportMachPort(uint port, int width, int height, VideoLayerFormat format)
    {
        Validate(width, height, format);
        if (port is 0 or uint.MaxValue) throw new ArgumentOutOfRangeException(nameof(port));
        return new(ImportNative(port, width, height, format == VideoLayerFormat.P010HlgBt2020 ? 1 : 0), width, height, format);
    }

    private sealed class PixelBufferHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        internal PixelBufferHandle(nint value) : base(true) => SetHandle(value);
        protected override bool ReleaseHandle() { ReleaseNative(handle); return true; }
    }

    private sealed class PortHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        internal PortHandle(uint value) : base(true) => SetHandle((nint)value);
        protected override bool ReleaseHandle() { ClosePortNative((uint)handle); return true; }
    }

    [DllImport(Library, EntryPoint = "hk_vt_surface_supported")] private static extern int IsSupportedNative();
    [DllImport(Library, EntryPoint = "hk_vt_surface_retain")] private static extern nint RetainNative(SafeHandle image);
    [DllImport(Library, EntryPoint = "hk_vt_surface_release")] private static extern void ReleaseNative(nint image);
    [DllImport(Library, EntryPoint = "hk_vt_surface_read")] private static extern int ReadNative(SafeHandle image, byte* bytes, int length);
    [DllImport(Library, EntryPoint = "hk_vt_surface_upload")] private static extern nint UploadNative(int width, int height, int hlg, byte* bytes, int length);
    [DllImport(Library, EntryPoint = "hk_vt_surface_scenes_supported")] private static extern int ScenesSupportedNative();
    [DllImport(Library, EntryPoint = "hk_vt_surface_compose_scene")] private static extern nint ComposeSceneNative(int width, int height, int hlg, int count, nint* images, int* layers, nint* masks);
    [DllImport(Library, EntryPoint = "hk_vt_surface_compose")] private static extern nint ComposeNative(int width, int height, int count, nint* images, int* layers);
    [DllImport(Library, EntryPoint = "hk_vt_surface_export")] private static extern uint ExportNative(SafeHandle image);
    [DllImport(Library, EntryPoint = "hk_vt_surface_close_port")] private static extern void ClosePortNative(uint port);
    [DllImport(Library, EntryPoint = "hk_vt_surface_import")] private static extern nint ImportNative(uint port, int width, int height, int hlg);
}
#endif
