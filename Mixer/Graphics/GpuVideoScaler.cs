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
    private Dictionary<(int Width, int Height), DmaBufVideoCompositor?>? pools;
#endif
    private bool disposed;

    /// <summary>Returns null to request CPU scaling if unavailable. Both dimensions
    /// must be half of the input, rounded down to even. The input remains borrowed.</summary>
    public GpuVideoFrame? TryScale(GpuVideoFrame source, int width, int height)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(source);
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
                if (!pools.TryGetValue((width, height), out var pool))
                {
                    // At most 12 half-size levels for an 8192-pixel canvas.
                    if (pools.Count >= 12) return null;
                    pools.Add((width, height), null);
                    pools[(width, height)] = pool = new DmaBufVideoCompositor(width, height);
                }
                return pool?.TryCompose([layer]);
            }
#endif
            return VideoCompositor.ComposeNative(width, height, [layer]);
        }
        catch (Exception error) when (GpuVideoCapabilities.Recoverable(error)) { return null; }
#if HAISHINKIT_VULKAN
        catch (Silk.NET.Core.Loader.SymbolLoadingException) { return null; }
#endif
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
#if !WINDOWS
        if (pools != null)
            foreach (var pool in pools.Values) pool?.Dispose();
#endif
    }
}
