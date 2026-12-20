#if !WINDOWS && HAISHINKIT_VULKAN
using HaishinKit.Mixer.Video;
using Silk.NET.Vulkan;

namespace HaishinKit.Mixer.Graphics;

internal readonly record struct DmaBufImageInfo(Format Format, DmaBufObject Object, Extent3D Extent,
    uint PlaneCount, SubresourceLayout First, SubresourceLayout Second, BufferImageCopy FirstCopy, BufferImageCopy SecondCopy)
{
    // A shared image has two Vulkan plane aspects. Independent objects may
    // use different modifiers. Copy raw R/RG texels without color conversion.
    internal static DmaBufImageInfo Describe(DmaBufLayout layout, DmaBufObject? uvObject, int offset, bool chroma)
    {
        if (!layout.IsValidFor(uvObject) || (chroma && !uvObject.HasValue))
            throw new NotSupportedException("Invalid DMA-BUF plane layout.");
        uint w = (uint)layout.Width, h = (uint)layout.Height;
        bool p010 = layout.Format == VideoLayerFormat.P010HlgBt2020;
        bool split = uvObject.HasValue;
        var surface = new Extent3D((uint)layout.SurfaceWidth, (uint)layout.SurfaceHeight, 1);
        var first = new DmaBufObject(layout.Size, layout.Modifier);
        var y = new SubresourceLayout { Offset = layout.YOffset, RowPitch = layout.YStride };
        var uv = new SubresourceLayout { Offset = layout.UVOffset, RowPitch = layout.UVStride };
        var yCopy = new BufferImageCopy((ulong)offset, 0, 0,
            new(split ? ImageAspectFlags.ColorBit : ImageAspectFlags.Plane0Bit, 0, 0, 1),
            default, new(w, h, 1));
        var uvCopy = new BufferImageCopy((ulong)offset + w * h * (p010 ? 2u : 1u), 0, 0,
            new(split ? ImageAspectFlags.ColorBit : ImageAspectFlags.Plane1Bit, 0, 0, 1),
            default, new(w / 2, h / 2, 1));
        if (chroma && uvObject is { } second)
        {
            if (((uv.Offset | uv.RowPitch) & (p010 ? 3UL : 1UL)) != 0)
                throw new NotSupportedException("Misaligned DMA-BUF chroma texels.");
            return new(p010 ? Format.R16G16Unorm : Format.R8G8Unorm, second, new(surface.Width / 2, surface.Height / 2, 1),
                1, uv, default, uvCopy, default);
        }
        if (split) return new(p010 ? Format.R16Unorm : Format.R8Unorm, first, surface, 1, y, default, yCopy, default);
        return new(p010 ? Format.G10X6B10X6R10X62Plane420Unorm3Pack16 : Format.G8B8R82Plane420Unorm,
            first, surface, 2, y, uv, yCopy, uvCopy);
    }
}
#endif
