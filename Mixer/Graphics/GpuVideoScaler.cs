using HaishinKit.Mixer.Video;

namespace HaishinKit.Mixer.Graphics;

/// <summary>Creates successive half-size SDR renditions on the original GPU.</summary>
/// <remarks>Use on a single output worker. Each returned frame owns an independent lease.
/// Vulkan buffers share each level across retained references to the same source picture.
/// Native surfaces use their platform compositor's sampling filter.</remarks>
public sealed class GpuVideoScaler : IDisposable
{
#if !WINDOWS
    // VA pools are tied to one resolution. Reusing one resizable compositor
    // would reopen every pool on every frame of a multi-level stream.
    private Dictionary<(int Width, int Height), (DmaBufVideoCompositor? Pool, GpuVideoDiagnostic? Failure)>? pools;
#endif
    private bool disposed;

    /// <summary>Returns null to request CPU scaling if unavailable. Both dimensions
    /// must be half of the input, rounded down to even. The input remains borrowed.</summary>
    public GpuVideoFrame? TryScale(GpuVideoFrame source, int width, int height) =>
        TryScale(source, width, height, out _);

    // A supported operation can also be declined without a native exception.
    internal GpuVideoFrame? TryScale(GpuVideoFrame source, int width, int height, out GpuVideoDiagnostic? failure)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(source);
        failure = null;
        if (source.Format != VideoLayerFormat.Nv12Bt601 || width < 2 || height < 2 ||
            width != ((source.Width / 2) & ~1) || height != ((source.Height / 2) & ~1)) return null;
        try
        {
#if HAISHINKIT_VULKAN
            if (source is VulkanVideoCompositor.Picture picture)
                return picture.TryScale(width, height);
#endif
            GpuVideoLayer layer = new(source, 0, 0, width, height);
#if !WINDOWS
            if (source is DmaBufFrame)
            {
                pools ??= [];
                var size = (width, height);
                if (!pools.TryGetValue(size, out var entry))
                {
                    // At most 12 half-size levels for an 8192-pixel canvas.
                    if (pools.Count >= 12) return null;
                    pools.Add(size, default);
                    // Only initialization failures persist. A later image may still compose.
                    try { entry.Pool = new DmaBufVideoCompositor(width, height); }
                    catch (Exception error) when (OptionalVulkan.Recoverable(error))
                    {
                        entry.Failure = GpuVideoReadback.ScalingFallback(error);
                    }
                    pools[size] = entry;
                }
                failure = entry.Failure;
                return entry.Pool?.TryCompose([layer]);
            }
#endif
            var result = VideoCompositor.ComposeNative(width, height, [layer], out var diagnostic);
            if (diagnostic?.Error != null) failure = diagnostic with { Stage = GpuVideoStage.Scaling };
            return result;
        }
        catch (Exception error) when (OptionalVulkan.Recoverable(error))
        {
            failure = GpuVideoReadback.ScalingFallback(error);
            return null;
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
#if !WINDOWS
        if (pools != null)
            foreach (var entry in pools.Values) entry.Pool?.Dispose();
#endif
    }
}
