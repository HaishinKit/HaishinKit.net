using HaishinKit.Mixer.Video;

namespace HaishinKit.Mixer.Graphics;

/// <summary>Storage available for the duration of one synchronous consumer call.</summary>
public enum VideoSurfaceStorage { Cpu, VulkanMapped, DxgiTexture, DmaBuf, IOSurface, VulkanBuffer }

/// <summary>A borrowed, completed NV12 or P010 frame. Never holds a transferable OS handle.</summary>
/// <remarks>
/// The producer owns the storage until the callback returns. Use Pixels synchronously or copy to
/// independently owned storage before queueing work. A DXGI texture is opaque and can be submitted
/// directly only to a codec on the device which produced it. No physical texture pitch is implied.
/// </remarks>
public readonly ref struct VideoSurface
{
    readonly ReadOnlySpan<byte> pixels;

    public int Width { get; }
    public int Height { get; }
    public VideoLayerFormat Format { get; }
    public VideoSurfaceStorage Storage { get; }
    public bool IsHostReadable => !pixels.IsEmpty;
    /// <summary>Packed Y and UV planes. A mapped Vulkan buffer is readable after its dispatch fence.</summary>
    public ReadOnlySpan<byte> Pixels => IsHostReadable ? pixels :
        throw new InvalidOperationException("The surface has no host mapping.");

    /// <summary>Copies one packed frame to caller-owned memory, including a mapped shared-memory slot.</summary>
    public bool TryCopyTo(Span<byte> destination)
    {
        if (!IsHostReadable || !pixels.TryCopyTo(destination)) return false;
        if (Storage == VideoSurfaceStorage.VulkanMapped) Interlocked.Increment(ref GpuVideoCounters.FrameReadbacks);
        return true;
    }

    internal VideoSurface(int width, int height, bool hlg, ReadOnlySpan<byte> data, VideoSurfaceStorage storage)
    {
        Width = width;
        Height = height;
        Format = hlg ? VideoLayerFormat.P010HlgBt2020 : VideoLayerFormat.Nv12Bt601;
        Storage = storage;
        pixels = data;
    }

#if WINDOWS
    internal DxgiNv12Frame? Texture { get; }

    internal VideoSurface(DxgiNv12Frame texture)
    {
        Width = texture.Width;
        Height = texture.Height;
        Format = VideoLayerFormat.Nv12Bt601;
        Storage = VideoSurfaceStorage.DxgiTexture;
        Texture = texture;
    }

    /// <summary>Same-device access is stricter than sharing an adapter or GPU model.</summary>
    public bool IsOnDevice(DxgiVideoDevice device) => Texture is { } frame &&
        ReferenceEquals(frame.Owner, device) && device.DevicePointer != 0 && frame.Pointer != 0;
#endif
}
