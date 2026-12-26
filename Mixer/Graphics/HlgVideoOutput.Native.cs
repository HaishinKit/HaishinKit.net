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
    volatile GpuVideoDiagnostic? lastGpuComposition;

    /// <summary>Why the last scene evaluated for native input by <see cref="MediaSendQueue.SendHlg"/>
    /// needed packed composition. Null initially, when <see cref="PreferGpuFrames"/> is disabled
    /// and after native composition or direct P010 handoff succeeds. Safe to read from another thread.</summary>
    /// <remarks>Updated before submission to a GPU sink, including for SDR conversion. Explicit packed
    /// composition reports PackedInputRequired. Direct GPU packets, sinks without GPU input and standalone
    /// Compose or ComposeSurface calls leave it unchanged. Output readback requests are tracked separately
    /// by <see cref="MediaSendQueue.LastGpuReadbackDiagnostic"/>.</remarks>
    public GpuVideoDiagnostic? LastGpuCompositionDiagnostic => lastGpuComposition;

    // Reuse decisions that can recur at frame rate. Never retain the scene itself.
    static readonly GpuVideoDiagnostic TooManyLayers = new(GpuVideoStage.Composition,
        GpuVideoFailure.LayerLimitExceeded, "Native HLG composition accepts at most 128 layers.");
    static readonly GpuVideoDiagnostic VulkanInput = new(GpuVideoStage.Composition,
        GpuVideoFailure.Unsupported, "This native compositor cannot import Vulkan playback buffers.");
    static readonly GpuVideoDiagnostic UploadBudget = new(GpuVideoStage.Upload,
        GpuVideoFailure.UploadBudgetExceeded, "Host images and masks exceed the 256 MiB upload budget.");
    static readonly GpuVideoDiagnostic UploadUnavailable = new(GpuVideoStage.Upload,
        GpuVideoFailure.Unsupported, "The output has no compatible device for host uploads.");
    static readonly GpuVideoDiagnostic UploadDeferred = new(GpuVideoStage.Upload,
        GpuVideoFailure.RetryDeferred, "Waiting to retry host uploads after a native scene failure.");
    static readonly GpuVideoDiagnostic CompositionDeferred = new(GpuVideoStage.Composition,
        GpuVideoFailure.RetryDeferred, "Waiting to retry native composition after an output requested readback.");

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
        var (frame, diagnostic) = TryRetainInput(scene, out composed);
        lastGpuComposition = diagnostic;
        return frame;
    }

    (GpuVideoFrame? Frame, GpuVideoDiagnostic? Diagnostic) TryRetainInput(ReadOnlySpan<VideoLayer> scene, out bool composed)
    {
        composed = false;
        if (!PreferGpuFrames) return default;
        if (vulkanEncoder)
        {
            if (Environment.TickCount64 < retryCompositionAt) return (null, CompositionDeferred);
            var picture = Compositor.TryComposeVulkanFrame(width, height, scene, out var diagnostic);
            composed = picture != null;
            return (picture, diagnostic);
        }
        var stage = GpuVideoStage.Composition;
#if !WINDOWS
        int reusable = 0;
#endif
        try
        {
            // Apply the input limit and validate every layer, including those covered by
            // the last opaque canvas. Only the remaining layers need device resources.
            if (scene.Length is < 1 or > 128) return (null, scene.IsEmpty ? null : TooManyLayers);
            int background = Nv12Compositor.ValidateAndFindBackground(width, height, scene, default, hlg: true);
            if (background > 0) scene = scene[background..];
            foreach (ref readonly var layer in scene)
                if (GpuPlaybackDecoderFactory.HasVulkanBuffer(layer)) return (null, VulkanInput);

            if (scene.Length == 1 && background >= 0 && scene[0].Format == VideoLayerFormat.P010HlgBt2020 &&
                GpuPlaybackDecoderFactory.Retain(scene[0]) is { } single)
                return (single, null);
            if (Compositor.Mode != VideoCompositorMode.Auto) return (null, VideoCompositor.PackedInputRequired);
            if (Environment.TickCount64 < retryCompositionAt) return (null, CompositionDeferred);

#if !WINDOWS
            if (OperatingSystem.IsMacOS() && AppleVideoFrame.SceneDiagnostic is { } failure) return (null, failure);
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
            using var inputs = new OwnedGpuLayers(scene, nativeLayers);
            // Retain the remaining scene before allocating uploads. This also keeps a late
            // decoder image from being evicted while earlier host layers are uploaded.
            int remaining = MaximumUploadBytes;
            for (int i = 0; i < scene.Length; i++)
            {
                ref readonly var layer = ref scene[i];
                // Even a retained decoder image uploads its host alpha plane.
                remaining -= layer.Alpha.Length;
                if (remaining < 0) return (null, UploadBudget);
                if (!inputs.TryRetain(i)) remaining -= layer.Pixels.Length;
                if (remaining < 0) return (null, UploadBudget);
            }
            bool needsUpload = remaining < MaximumUploadBytes;
            if (needsUpload && Environment.TickCount64 < retryUploadAt) return (null, UploadDeferred);
#if !WINDOWS
            if (OperatingSystem.IsLinux() && Compositor.PrepareLinuxComposition(width, height, requiresCompute) is { } unavailable)
                return (null, unavailable);
#endif
            stage = GpuVideoStage.Upload;
            for (int i = 0; i < scene.Length; i++)
            {
                if (inputs.Layers[i].Frame != null)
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
                var image = Upload(scene[i], i);
                if (image == null) return (null, UploadUnavailable);
                inputs.Adopt(i, image);
                GpuPlaybackDecoderFactory.CountReupload(scene[i].Pixels);
            }
            stage = GpuVideoStage.Composition;
            var result = Compositor.TryComposeGpu(width, height, inputs.Layers, out var diagnostic);
            // Recoverable compute or import failures also return null. Avoid uploading
            // the same scene at full frame rate when the device cannot composite it.
            composed = result != null;
            if (!composed && needsUpload) retryUploadAt = Environment.TickCount64 + 1000;
#if !WINDOWS
            if (result != null) reusable = scene.Length;
#endif
            return (result, diagnostic);
        }
        catch (Exception error) when (GpuVideoCapabilities.Recoverable(error))
        {
            // Avoid reopening a failed surface pool for every frame. Native-only scenes
            // can still use the compositor immediately.
            retryUploadAt = Environment.TickCount64 + 1000;
            // No submission yet. The original scene is still available for packed composition.
            return (null, GpuVideoDiagnostic.From(stage, error, GpuVideoDevices.SelectedId));
        }
#if !WINDOWS
        finally { ReleaseUploads(reusable); }
#endif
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
