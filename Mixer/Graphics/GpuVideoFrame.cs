using HaishinKit.Codecs;
using HaishinKit.Mixer.Video;

namespace HaishinKit.Mixer.Graphics;

/// <summary>An owned reference to a completed, immutable native image.</summary>
/// <remarks>Retain before handing off to another thread. Each reference is disposed independently.
/// Do not dispose a reference concurrently with its use. ByteCount is the packed size, excluding padding.</remarks>
public abstract class GpuVideoFrame : IDisposable
{
    protected GpuVideoFrame(int width, int height, VideoLayerFormat format, VideoSurfaceStorage storage)
    {
        if (width < 2 || height < 2 || ((width | height) & 1) != 0)
            throw new ArgumentOutOfRangeException(nameof(width));
        if (!Enum.IsDefined(format)) throw new ArgumentOutOfRangeException(nameof(format));
        if (storage is not (VideoSurfaceStorage.DxgiTexture or VideoSurfaceStorage.IOSurface or VideoSurfaceStorage.DmaBuf or VideoSurfaceStorage.VulkanBuffer))
            throw new ArgumentOutOfRangeException(nameof(storage));
        ByteCount = checked(width * (height / 2) * (format == VideoLayerFormat.P010HlgBt2020 ? 6 : 3));
        Width = width;
        Height = height;
        Format = format;
        Storage = storage;
    }

    public int Width { get; }
    public int Height { get; }
    public VideoLayerFormat Format { get; }
    public VideoSurfaceStorage Storage { get; }
    public int ByteCount { get; }
    public abstract GpuVideoFrame Retain();
    public abstract bool TryCopyTo(Span<byte> destination);
    public abstract void Dispose();
}

/// <summary>Describes a borrowed frame and optional alpha mask. Keep both live and immutable through composition.
/// Copying this descriptor does not retain the frame.</summary>
public readonly record struct GpuVideoLayer(GpuVideoFrame Frame, int X, int Y, int DrawWidth, int DrawHeight, byte Opacity = 255)
{
    /// <summary>Attach the placement and color metadata of a source layer to its native image.</summary>
    public GpuVideoLayer(GpuVideoFrame frame, in VideoLayer layer)
        : this(frame, layer.X, layer.Y, layer.DrawWidth, layer.DrawHeight, layer.Opacity)
    {
        if (frame.Width != layer.Width || frame.Height != layer.Height)
            throw new ArgumentException("Layer and frame dimensions must match.", nameof(layer));
        Alpha = layer.Alpha;
        CornerRadius = layer.CornerRadius;
        ClipSize = layer.ClipSize;
        Format = layer.Format;
    }

    private readonly VideoLayerFormat? sourceFormat;
    /// <summary>Logical color format. NV12 images can carry different transfer and matrix tags.</summary>
    public VideoLayerFormat Format { get => sourceFormat ?? Frame?.Format ?? default; init => sourceFormat = value; }
    /// <summary>Optional tightly packed alpha plane, one byte per source pixel.</summary>
    public ReadOnlyMemory<byte> Alpha { get; init; }
    public double CornerRadius { get; init => field = double.IsFinite(value) && value > 0 ? value : 0; }
    internal (int Width, int Height) ClipSize { get; init; }
    public int MaskWidth => ClipSize.Width > 0 ? ClipSize.Width : DrawWidth;
    public int MaskHeight => ClipSize.Height > 0 ? ClipSize.Height : DrawHeight;
    internal float EffectiveRadius => (float)Math.Min(CornerRadius, Math.Min(MaskWidth, MaskHeight) / 2d);
    public bool HasMask => !Alpha.IsEmpty || CornerRadius > 0;
    // Check color compatibility separately. NV12 transfer tags can differ from the physical format.
    internal bool IsOpaqueCanvas(int width, int height) =>
        X == 0 && Y == 0 && Frame.Width == width && Frame.Height == height && DrawWidth == width && DrawHeight == height &&
        Opacity == 255 && !HasMask;

    // After validating the entire scene, retain an opaque P010 foreground without an RGB round trip.
    // Saturated HLG code values can otherwise change even though every other layer is hidden.
    internal bool IsOpaqueHlgCanvas(int width, int height) =>
        Format == VideoLayerFormat.P010HlgBt2020 && IsOpaqueCanvas(width, height);

    private bool IsMaskValid => Frame != null && (Alpha.IsEmpty || Alpha.Length == (long)Frame.Width * Frame.Height);
    internal bool IsValid(bool hlg) => IsMaskValid && DrawWidth > 0 && DrawHeight > 0 &&
        ((X | Y | DrawWidth | DrawHeight) & 1) == 0 && Enum.IsDefined(Format) &&
        (Format == VideoLayerFormat.P010HlgBt2020) == (Frame.Format == VideoLayerFormat.P010HlgBt2020) &&
        (hlg || Format is VideoLayerFormat.Nv12Bt601 or VideoLayerFormat.Nv12SrgbBt601);
}

/// <summary>The decoder owns this reference until the callback returns. Retain to queue a frame.</summary>
public delegate void GpuVideoDecoderOutput(GpuVideoFrame frame, TimeSpan presentationTime, TimeSpan duration);

/// <summary>Direct input to a compatible hardware encoder. The caller retains ownership.</summary>
public interface IGpuVideoEncoder
{
    bool CanEncode(GpuVideoFrame frame);
    IReadOnlyList<EncodedSample> EncodeGpu(GpuVideoFrame frame, long time, long duration);
}

/// <summary>Only Readback requests a host copy. Skipped means this output needs no video.</summary>
public enum GpuVideoSubmission { Readback, Accepted, Skipped }

/// <summary>Called on the output thread with a borrowed GPU image.</summary>
public interface IGpuVideoOutput
{
    GpuVideoSubmission SubmitGpuVideo(TimeSpan presentationTime, GpuVideoFrame frame);
}
