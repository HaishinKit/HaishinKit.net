using HaishinKit.Mixer.Video;

namespace HaishinKit.Mixer.Graphics;

public sealed partial class HlgVideoOutput
{
    // One encoder worker per output. Do not keep decoder images or alpha planes between frames.
    bool vulkanEncoder;
    internal void SetPublishingBackend(string? backend) => vulkanEncoder = backend == "vulkan";
    GpuVideoLayer[] nativeLayers = [];
    // Limit extra device storage for host images, separately from the decoder window.
    const int MaximumUploadBytes = 256 * 1024 * 1024;
    long retryUploadAt, retryCompositionAt;
#if WINDOWS
    readonly DxgiVideoDevice? uploadDevice;
#else
    (int Width, int Height, VideoLayerFormat Format, DmaBufUploader? Pool)[] uploads = [];

    void ReleaseUploads(int start = 0)
    {
        for (int i = start; i < uploads.Length; i++)
        {
            uploads[i].Pool?.Dispose();
            uploads[i] = default;
        }
    }
#endif

    // An encoder can accept the decoder image but reject the compositor's output
    // texture or modifier. Back off only the latter, independently for each output.
    internal void DeferNativeComposition()
    {
        retryCompositionAt = Environment.TickCount64 + 1000;
#if !WINDOWS
        ReleaseUploads();
#endif
    }

    internal GpuVideoFrame? RetainInput(ReadOnlySpan<VideoLayer> scene, out bool composed)
    {
        composed = false;
        if (!PreferGpuFrames) return null;
        if (vulkanEncoder)
        {
            if (Environment.TickCount64 < retryCompositionAt) return null;
            var picture = Compositor.TryComposeVulkanFrame(width, height, scene);
            composed = picture != null;
            return picture;
        }
        if (scene.Length is < 1 or > 128)
        {
#if !WINDOWS
            ReleaseUploads();
#endif
            return null;
        }
        foreach (ref readonly var layer in scene)
        {
            if (!GpuPlaybackDecoderFactory.HasVulkanBuffer(layer)) continue;
#if !WINDOWS
            ReleaseUploads();
#endif
            return null;
        }
        ref readonly var first = ref scene[0];
        if (scene.Length == 1 && first is { Format: VideoLayerFormat.P010HlgBt2020, X: 0, Y: 0, Opacity: 255, CornerRadius: 0 } &&
            first.Alpha.IsEmpty && first.Width == width && first.Height == height &&
            first.DrawWidth == width && first.DrawHeight == height && GpuPlaybackDecoderFactory.Retain(first) is { } single)
        {
#if !WINDOWS
            ReleaseUploads();
#endif
            return single;
        }
        if (Compositor.Mode != VideoCompositorMode.Auto || Environment.TickCount64 < retryCompositionAt) return null;

        int count = 0;
#if !WINDOWS
        int reusable = 0;
#endif
        try
        {
#if !WINDOWS
            if (OperatingSystem.IsMacOS() && !AppleVideoFrame.SupportsScenes) return null;
            bool requiresCompute = false;
            if (OperatingSystem.IsLinux())
            {
                // VPP can clip and scale opaque P010 over a video-black base.
                foreach (ref readonly var layer in scene)
                    if (layer.Format != VideoLayerFormat.P010HlgBt2020 || layer.Opacity != 255 ||
                        layer.CornerRadius != 0 || !layer.Alpha.IsEmpty)
                    {
                        requiresCompute = true;
                        break;
                    }
                if (scene.Length > uploads.Length) Array.Resize(ref uploads, scene.Length);
            }
#endif
            if (nativeLayers.Length < scene.Length) Array.Resize(ref nativeLayers, scene.Length);
            // Retain the complete scene before allocating uploads. This also keeps a late
            // decoder image from being evicted while earlier host layers are uploaded.
            int remaining = MaximumUploadBytes;
            foreach (ref readonly var layer in scene)
            {
                Nv12Compositor.ValidateLayer(layer, default, hlg: true);
                // Even a retained decoder image uploads its host alpha plane.
                remaining -= layer.Alpha.Length;
                if (remaining < 0) return null;
                if (GpuPlaybackDecoderFactory.Retain(layer) is { } image)
                    nativeLayers[count] = new(image, layer);
                else
                    remaining -= layer.Pixels.Length;
                count++;
                if (remaining < 0) return null;
            }
            bool needsUpload = remaining < MaximumUploadBytes;
            if (needsUpload && Environment.TickCount64 < retryUploadAt) return null;
#if !WINDOWS
            if (OperatingSystem.IsLinux() && !Compositor.PrepareLinuxComposition(width, height, requiresCompute)) return null;
#endif
            for (int i = 0; i < count; i++)
            {
                if (nativeLayers[i].Frame != null)
                {
#if !WINDOWS
                    if (i < uploads.Length)
                    {
                        uploads[i].Pool?.Dispose();
                        uploads[i] = default;
                    }
#endif
                    continue;
                }
                ref readonly var layer = ref scene[i];
                var image = Upload(layer, i);
                if (image == null) return null;
                nativeLayers[i] = new(image, layer);
            }
            var result = Compositor.TryComposeGpu(width, height, nativeLayers.AsSpan(0, count));
            // Recoverable compute or import failures also return null. Avoid uploading
            // the same scene at full frame rate when the device cannot composite it.
            composed = result != null;
            if (!composed && needsUpload) retryUploadAt = Environment.TickCount64 + 1000;
#if !WINDOWS
            if (result != null) reusable = count;
#endif
            return result;
        }
        catch (Exception error) when (GpuVideoCapabilities.Recoverable(error))
        {
            // Avoid reopening a failed surface pool for every frame. Native-only scenes
            // can still use the compositor immediately.
            retryUploadAt = Environment.TickCount64 + 1000;
            // No submission yet. The original scene is still available for packed composition.
            return null;
        }
        finally
        {
            for (int i = 0; i < count; i++)
            {
                nativeLayers[i].Frame?.Dispose();
                nativeLayers[i] = default;
            }
#if !WINDOWS
            ReleaseUploads(reusable);
#endif
        }
    }

    GpuVideoFrame? Upload(in VideoLayer layer, int index)
    {
#if WINDOWS
        if (uploadDevice == null) return null;
#endif
        using var pixels = GpuPlaybackDecoderFactory.BorrowPixels(layer.Pixels);
        bool hlg = layer.Format == VideoLayerFormat.P010HlgBt2020;
#if WINDOWS
        return hlg ? uploadDevice.UploadP010(layer.Width, layer.Height, pixels.Span)
            : uploadDevice.UploadNv12(layer.Width, layer.Height, pixels.Span);
#else
        if (OperatingSystem.IsMacOS())
            return AppleVideoFrame.Upload(layer.Width, layer.Height,
                hlg ? VideoLayerFormat.P010HlgBt2020 : VideoLayerFormat.Nv12Bt601, pixels.Span);
        if (!OperatingSystem.IsLinux()) return null;
        // Pool layout follows the physical image. GpuVideoLayer retains the SDR color tag.
        var format = hlg ? VideoLayerFormat.P010HlgBt2020 : VideoLayerFormat.Nv12Bt601;
        ref var entry = ref uploads[index];
        if (entry.Pool == null || entry.Width != layer.Width || entry.Height != layer.Height || entry.Format != format)
        {
            entry.Pool?.Dispose();
            entry = default;
            entry = (layer.Width, layer.Height, format, new DmaBufUploader(layer.Width, layer.Height, format));
        }
        return entry.Pool.Upload(pixels.Span);
#endif
    }
}
