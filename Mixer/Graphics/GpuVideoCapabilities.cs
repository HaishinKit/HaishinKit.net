using HaishinKit.Codecs;
using HaishinKit.Mixer.Video;
using HaishinKit.Streaming;
using System.Runtime.InteropServices;

namespace HaishinKit.Mixer.Graphics;

/// <summary>Native NV12 handoff for a given canvas. Probe once on a render worker.
/// This tests the surface path, not individual codec profiles. A specific stream, device,
/// modifier or scene may still require host memory. Check IGpuVideoEncoder.CanEncode before submission.</summary>
public readonly record struct GpuVideoCapabilities
{
    public VideoSurfaceStorage? Storage { get; }
    public int MaximumLayers { get; }

    /// <summary>Native SDR composition can apply rounded corners and per-pixel alpha.
    /// Individual formats, imports and scene sizes still require a successful submission.</summary>
    public bool SupportsMasks { get; }

    private GpuVideoCapabilities(VideoSurfaceStorage storage, int layers, bool supportsMasks = false) =>
        (Storage, MaximumLayers, SupportsMasks) = (storage, layers, supportsMasks);

    internal static bool ValidCanvas(int width, int height) =>
        width is >= 2 and <= 8192 && height is >= 2 and <= 8192 && ((width | height) & 1) == 0;

    /// <summary>Uploads one NV12 image and independently tries rectangular and masked two-layer
    /// composition on the selected device. An upload alone establishes only pass-through support.</summary>
    public static GpuVideoCapabilities Probe(int width, int height) => Probe(width, height, out _);

    /// <summary>Probes the current preference on a worker and reports failures in submission order.
    /// An empty list means all tests passed. A composition failure still permits native handoff
    /// when Storage is set. The probe disposes all temporary resources before returning.</summary>
    public static GpuVideoCapabilities Probe(int width, int height, out IReadOnlyList<GpuVideoDiagnostic> diagnostics)
        => ValidateProbe(width, height, GpuVideoDevices.SelectedId, out diagnostics)
            ? ProbeValidated(width, height, out diagnostics) : default;

    internal static GpuVideoCapabilities ProbeValidated(int width, int height, out IReadOnlyList<GpuVideoDiagnostic> diagnostics)
    {
        var binding = GpuVideoDevices.Bind();
        var stage = GpuVideoStage.Initialization;
        GpuVideoCapabilities fallback = default;
        try
        {
#if WINDOWS
            using var device = new DxgiVideoDevice();
            return ProbeDevice(device, width, height, out diagnostics);
#else
            if (NativeVideoRoutes.Current.Storage == VideoSurfaceStorage.IOSurface)
            {
                if (AppleVideoFrame.InitializationError is { } error)
                {
                    diagnostics = [GpuVideoDiagnostic.From(stage, error, binding?.Device.Id)];
                    return default;
                }
                stage = GpuVideoStage.Upload;
                var pixels = ProbePixels(width, height);
                using var image = AppleVideoFrame.Upload(width, height, VideoLayerFormat.Nv12Bt601, pixels);
                return ProbeLayers(image, pixels, layers => AppleVideoFrame.Compose(width, height, layers), out diagnostics);
            }

            using var pool = new DmaBufUploader(width, height);
            stage = GpuVideoStage.Upload;
            var data = ProbePixels(width, height);
            using var input = pool.Upload(data);
            stage = GpuVideoStage.Composition;
            fallback = new(input.Storage, 1);
            using var compositor = new DmaBufVideoCompositor(width, height);
            return ProbeLayers(input, data, compositor.TryCompose, out diagnostics, compositor.LayerLimit);
#endif
        }
        catch (Exception error) when (Recoverable(error))
        {
            diagnostics = [GpuVideoDiagnostic.From(stage, error, binding?.Device.Id)];
            return fallback;
        }
    }

    internal static bool ValidateProbe(int width, int height, string? deviceId,
        out IReadOnlyList<GpuVideoDiagnostic> diagnostics)
    {
        if (!ValidCanvas(width, height))
        {
            diagnostics = [new(GpuVideoStage.Initialization, GpuVideoFailure.InvalidCanvas,
                "Expected even dimensions in the range 2–8192.", deviceId)];
            return false;
        }
        if (NativeVideoRoutes.Current.Storage == null)
        {
            diagnostics = [new(GpuVideoStage.Initialization, GpuVideoFailure.Unsupported,
                "This target has no native GPU surface provider.", deviceId)];
            return false;
        }
        diagnostics = [];
        return true;
    }

#if WINDOWS
    /// <summary>Tests NV12 upload, rectangular composition and masked composition on the supplied
    /// D3D11 device. The caller owns the device and must keep it alive through this call.</summary>
    public static GpuVideoCapabilities Probe(DxgiVideoDevice device, int width, int height) =>
        Probe(device, width, height, out _);

    /// <summary>Probes a caller-owned D3D11 device, reporting upload and composition failures.
    /// Keep the device alive until the call returns. The probe never disposes it.</summary>
    public static GpuVideoCapabilities Probe(DxgiVideoDevice device, int width, int height,
        out IReadOnlyList<GpuVideoDiagnostic> diagnostics)
    {
        ArgumentNullException.ThrowIfNull(device);
        return ValidateProbe(width, height, GpuVideoDevices.SelectedId, out diagnostics)
            ? ProbeDevice(device, width, height, out diagnostics) : default;
    }

    private static GpuVideoCapabilities ProbeDevice(DxgiVideoDevice device, int width, int height,
        out IReadOnlyList<GpuVideoDiagnostic> diagnostics)
    {
        try
        {
            var pixels = ProbePixels(width, height);
            using var image = device.UploadNv12(width, height, pixels);
            return ProbeLayers(image, pixels, layers => DxgiNv12Frame.Compose(width, height, layers), out diagnostics);
        }
        catch (Exception error) when (Recoverable(error))
        {
            diagnostics = [GpuVideoDiagnostic.From(GpuVideoStage.Upload, error, GpuVideoDevices.SelectedId)];
            return default;
        }
    }
#endif

    // A neutral NV12 image doubles as a half-transparent alpha mask after the upload.
    private static byte[] ProbePixels(int width, int height)
    {
        var pixels = new byte[width * height * 3 / 2];
        pixels.AsSpan().Fill(128);
        return pixels;
    }

    private static GpuVideoCapabilities ProbeLayers(GpuVideoFrame image, ReadOnlyMemory<byte> pixels,
        Func<ReadOnlySpan<GpuVideoLayer>, GpuVideoFrame?> compose,
        out IReadOnlyList<GpuVideoDiagnostic> diagnostics, int layerLimit = 128)
    {
        var layer = new GpuVideoLayer(image, 0, 0, image.Width, image.Height);
        List<GpuVideoDiagnostic>? failures = null;
        bool rectangular = TryCompose(layer, GpuVideoStage.Composition);
        bool masked = TryCompose(layer with { Alpha = pixels[..(image.Width * image.Height)], CornerRadius = 8 },
            GpuVideoStage.MaskedComposition);
        diagnostics = failures == null ? [] : failures.AsReadOnly();
        return new(image.Storage, rectangular || masked ? layerLimit : 1, masked);

        bool TryCompose(GpuVideoLayer overlay, GpuVideoStage stage)
        {
            try
            {
                using var result = compose([layer, overlay]);
                if (result != null) return true;
                (failures ??= []).Add(new(stage, GpuVideoFailure.Unsupported,
                    $"The {image.Storage} compositor declined the test layers.", GpuVideoDevices.SelectedId));
            }
            catch (Exception error) when (Recoverable(error))
            {
                (failures ??= []).Add(GpuVideoDiagnostic.From(stage, error, GpuVideoDevices.SelectedId));
            }
            return false;
        }
    }

    private NativeVideoRoutes Routes => new(Storage);

    /// <summary>Checks routing for the SDR playback adapter. Null means the platform default.</summary>
    public bool SupportsDecoderRoute(VideoStreamCodec codec, string? backend = null) =>
        Routes.SupportsDecoder(codec, backend);

    /// <summary>Checks the matching SDR encoder family. Use CodecCapabilities for encoder initialization.</summary>
    public bool SupportsEncoderRoute(VideoStreamCodec codec, string? backend = null, int maxBFrames = 0) =>
        maxBFrames >= 0 && Routes.SupportsEncoder(codec, backend, hlg: false) &&
        (maxBFrames == 0 || maxBFrames <= (CodecCapabilities.GetBFrameEncoder(codec, backend)?.MaxBFrames ?? 0));

    /// <summary>Checks native P010 input routing. Actual Main10 support and device
    /// compatibility must be checked with the encoder. HLG does not accept B-frame overrides.</summary>
    public bool SupportsHlgEncoderRoute(VideoStreamCodec codec, string? backend = null) =>
        Routes.SupportsEncoder(codec, backend, hlg: true);

    /// <summary>Checks placement, image types and ownership without submitting any commands.</summary>
    public static bool CanCompose(int width, int height, ReadOnlySpan<GpuVideoLayer> layers)
        => CanCompose(width, height, layers, hlg: false);

    /// <summary>Checks native P010 composition without allocating an output or submitting work.
    /// Driver support for the specific input textures is tested when composing.</summary>
    public static bool CanComposeHlg(int width, int height, ReadOnlySpan<GpuVideoLayer> layers)
        => CanCompose(width, height, layers, hlg: true);

    internal static bool CanCompose(int width, int height, ReadOnlySpan<GpuVideoLayer> layers, bool hlg) =>
        NativeVideoRoutes.Current.Storage is { } storage && CanCompose(width, height, layers, hlg, storage);

    internal static bool CanCompose(int width, int height, ReadOnlySpan<GpuVideoLayer> layers,
        bool hlg, VideoSurfaceStorage storage)
    {
        if (!ValidCanvas(width, height) || layers.Length is < 1 or > 128) return false;
#if WINDOWS
        if (storage != VideoSurfaceStorage.DxgiTexture || layers[0].Frame is not DxgiVideoFrame first) return false;
#endif
        foreach (ref readonly var layer in layers)
        {
            if (!layer.IsValid(hlg) || layer.DrawWidth > 8192 || layer.DrawHeight > 8192) return false;
#if WINDOWS
            if (layer.Frame is not DxgiVideoFrame frame || !frame.IsOnDevice(first.Owner) ||
                frame.Width > 8192 || frame.Height > 8192) return false;
#else
            if (layer.X is < -8192 or > 8192 || layer.Y is < -8192 or > 8192) return false;
            if (storage == VideoSurfaceStorage.DmaBuf)
            {
                if (layer.Frame is not DmaBufFrame dma || dma.Image.IsClosed ||
                    layer.MaskWidth > 8192 || layer.MaskHeight > 8192) return false;
            }
            else if (storage != VideoSurfaceStorage.IOSurface || layer.Frame is not AppleVideoFrame image ||
                image.Image.IsClosed || ((hlg || layer.HasMask) && !AppleVideoFrame.SupportsScenes)) return false;
#endif
        }
        return true;
    }

    internal static bool Recoverable(Exception error) => error is NotSupportedException or NotImplementedException or InvalidOperationException
        or ArgumentException or ExternalException or InvalidCastException or UnauthorizedAccessException
        or IOException or InvalidDataException or DllNotFoundException or EntryPointNotFoundException
        or BadImageFormatException or TimeoutException or OverflowException;
}
