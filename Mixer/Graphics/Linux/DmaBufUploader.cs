#if !WINDOWS
using HaishinKit.Codecs.Linux;
using HaishinKit.Mixer.Video;
using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;

namespace HaishinKit.Mixer.Graphics;

/// <summary>Uploads a packed CPU frame to a reusable VA-API pool. Exported frames
/// are independent of the uploader. Create, use and dispose on the mixer thread.</summary>
public sealed unsafe class DmaBufUploader : IDisposable
{
    private readonly Pool pool;
    private readonly int byteCount;

    public DmaBufUploader(int width, int height, VideoLayerFormat format = VideoLayerFormat.Nv12Bt601)
    {
        if (width is < 2 or > 8192 || (width & 1) != 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (height is < 2 or > 8192 || (height & 1) != 0) throw new ArgumentOutOfRangeException(nameof(height));
        if (format is not (VideoLayerFormat.Nv12Bt601 or VideoLayerFormat.P010HlgBt2020))
            throw new ArgumentOutOfRangeException(nameof(format));
        DmaBufFrame.RequireBridge();
        bool hlg = format == VideoLayerFormat.P010HlgBt2020;
        byteCount = width * height * 3 / (hlg ? 1 : 2);
        pool = hk_va_surface_pool(width, height, hlg ? 1 : 0);
        if (!pool.IsInvalid) return;
        pool.Dispose();
        throw VaapiDevice.Unavailable($"Could not create a VA-API surface pool on {VaapiDevice.RenderNode}.");
    }

    public DmaBufFrame Upload(ReadOnlySpan<byte> pixels)
    {
        ObjectDisposedException.ThrowIf(pool.IsClosed, this);
        if (pixels.Length != byteCount) throw new ArgumentException("Expected a complete packed frame.", nameof(pixels));
        fixed (byte* input = pixels)
        {
            var image = hk_va_surface_upload(pool, input, byteCount, out var layout);
            if (DmaBufFrame.Validate(image, layout, out var uvObject)) return new DmaBufFrame(image, layout, uvObject);
            image.Dispose();
            throw VaapiDevice.Unavailable("The VA-API driver could not export a supported DRM PRIME layout.");
        }
    }

    public void Dispose() => pool.Dispose();

    sealed class Pool() : SafeHandleZeroOrMinusOneIsInvalid(true)
    {
        protected override bool ReleaseHandle() { hk_va_surface_pool_release(handle); return true; }
    }

    [DllImport("hkvaapi")] static extern Pool hk_va_surface_pool(int width, int height, int hlg);
    [DllImport("hkvaapi")] static extern void hk_va_surface_pool_release(nint pool);
    [DllImport("hkvaapi")] static extern DmaBufFrame.Handle hk_va_surface_upload(Pool pool, byte* pixels, int size, out DmaBufLayout layout);
}
#endif
