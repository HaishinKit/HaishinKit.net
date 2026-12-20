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

    public static GpuVideoCapabilities Probe(int width, int height)
    {
        if (width is < 2 or > 8192 || height is < 2 or > 8192 || ((width | height) & 1) != 0)
            return default;
        try
        {
#if WINDOWS
            if (!OperatingSystem.IsWindows()) return default;
            using var device = new DxgiVideoDevice();
            return Probe(device, width, height);
#else
            if (OperatingSystem.IsMacOS() && AppleVideoFrame.IsSupported)
                return new(VideoSurfaceStorage.IOSurface, 128, AppleVideoFrame.SupportsScenes);
            if (OperatingSystem.IsLinux())
            {
                using var pool = new DmaBufUploader(width, height);
                using var image = pool.Upload(new byte[width * height * 3 / 2]);
                var limit = DmaBufVideoCompositor.ProbeLayerLimit(width, height, image);
                int masked = 0;
                try { masked = DmaBufVideoCompositor.ProbeLayerLimit(width, height, image, compute: true); }
                catch (Exception error) when (Recoverable(error)) { }
                return new(VideoSurfaceStorage.DmaBuf, Math.Max(1, Math.Max(limit, masked)), masked > 0);
            }
            return default;
#endif
        }
        catch (Exception error) when (Recoverable(error)) { return default; }
    }

#if WINDOWS
    /// <summary>Tests D3D11 on the actual shared device. A failed compute probe still allows NV12 pass-through.</summary>
    public static GpuVideoCapabilities Probe(DxgiVideoDevice device, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(device);
        if (width is < 2 or > 8192 || height is < 2 or > 8192 || ((width | height) & 1) != 0)
            return default;
        try
        {
            using var image = device.UploadNv12(width, height, new byte[width * height * 3 / 2]);
            try
            {
                GpuVideoLayer layer = new(image, 0, 0, width, height);
                using var composite = DxgiNv12Frame.Compose(width, height, [layer, layer]);
                return new(VideoSurfaceStorage.DxgiTexture, 128, true);
            }
            catch (Exception error) when (Recoverable(error)) { }
            return new(VideoSurfaceStorage.DxgiTexture, 1);
        }
        catch (Exception error) when (Recoverable(error)) { return default; }
    }
#endif

    /// <summary>Checks routing for the SDR playback adapter. Null means the platform default.</summary>
    public bool SupportsDecoderRoute(VideoStreamCodec codec, string? backend = null) =>
        codec is VideoStreamCodec.H264AnnexB or VideoStreamCodec.HevcAnnexB or VideoStreamCodec.Av1 && Storage switch
        {
            VideoSurfaceStorage.DxgiTexture => backend is null or "media-foundation" or "nvdec",
            VideoSurfaceStorage.IOSurface => backend is null or "video-toolbox",
            VideoSurfaceStorage.DmaBuf => backend is null or "vaapi" or "nvdec",
            _ => false
        };

    /// <summary>Checks the matching SDR encoder family. Use CodecCapabilities for encoder initialization.</summary>
    public bool SupportsEncoderRoute(VideoStreamCodec codec, string? backend = null, int maxBFrames = 0)
    {
        if (maxBFrames < 0 || (maxBFrames > 0 &&
            maxBFrames > (CodecCapabilities.GetBFrameEncoder(codec, backend)?.MaxBFrames ?? 0))) return false;
        bool avcOrHevc = codec is VideoStreamCodec.H264AnnexB or VideoStreamCodec.HevcAnnexB;
        if (backend == "nvenc")
            return (avcOrHevc || codec == VideoStreamCodec.Av1) &&
                Storage is VideoSurfaceStorage.DxgiTexture or VideoSurfaceStorage.DmaBuf;
        return Storage switch
        {
            VideoSurfaceStorage.DxgiTexture => avcOrHevc && backend is null or "media-foundation",
            VideoSurfaceStorage.IOSurface => avcOrHevc && backend is null or "video-toolbox",
            VideoSurfaceStorage.DmaBuf => backend == "vaapi" && (avcOrHevc || codec == VideoStreamCodec.Av1),
            _ => false
        };
    }

    /// <summary>Checks native P010 input routing. Actual Main10 support and device
    /// compatibility must be checked with the encoder. HLG does not accept B-frame overrides.</summary>
    public bool SupportsHlgEncoderRoute(VideoStreamCodec codec, string? backend = null) => Storage switch
    {
        VideoSurfaceStorage.DxgiTexture or VideoSurfaceStorage.DmaBuf
            when backend == "nvenc" => codec is VideoStreamCodec.HevcAnnexB or VideoStreamCodec.Av1,
        VideoSurfaceStorage.DxgiTexture => codec == VideoStreamCodec.HevcAnnexB && backend is null or "media-foundation",
        VideoSurfaceStorage.IOSurface => codec == VideoStreamCodec.HevcAnnexB && backend is null or "video-toolbox",
        VideoSurfaceStorage.DmaBuf => backend == "vaapi" && codec is VideoStreamCodec.HevcAnnexB or VideoStreamCodec.Av1,
        _ => false
    };

    /// <summary>Checks placement, image types and ownership without submitting any commands.</summary>
    public static bool CanCompose(int width, int height, ReadOnlySpan<GpuVideoLayer> layers)
        => CanCompose(width, height, layers, hlg: false);

    /// <summary>Checks native P010 composition without allocating an output or submitting work.
    /// Driver support for the specific input textures is tested when composing.</summary>
    public static bool CanComposeHlg(int width, int height, ReadOnlySpan<GpuVideoLayer> layers)
        => CanCompose(width, height, layers, hlg: true);

    internal static bool CanCompose(int width, int height, ReadOnlySpan<GpuVideoLayer> layers, bool hlg)
    {
#if WINDOWS
        return DxgiVideoDevice.CanBlend(width, height, layers, hlg);
#else
        if (OperatingSystem.IsLinux()) return DmaBufVideoCompositor.CanCompose(width, height, layers,
            hlg ? VideoLayerFormat.P010HlgBt2020 : VideoLayerFormat.Nv12Bt601);
        if (!OperatingSystem.IsMacOS() || layers.Length is < 1 or > 128 ||
            width is < 2 or > 8192 || height is < 2 or > 8192 || ((width | height) & 1) != 0) return false;
        foreach (ref readonly var layer in layers)
            if (layer.Frame is not AppleVideoFrame image || image.Image.IsClosed || !layer.IsValid(hlg) ||
                ((hlg || layer.HasMask) && !AppleVideoFrame.SupportsScenes) ||
                layer.X is < -8192 or > 8192 || layer.Y is < -8192 or > 8192 ||
                layer.DrawWidth > 8192 || layer.DrawHeight > 8192) return false;
        return true;
#endif
    }

    internal static bool Recoverable(Exception error) => error is NotSupportedException or NotImplementedException or InvalidOperationException
        or ArgumentException or ExternalException or InvalidCastException or UnauthorizedAccessException
        or IOException or InvalidDataException or DllNotFoundException or EntryPointNotFoundException
        or BadImageFormatException or TimeoutException or OverflowException;
}
