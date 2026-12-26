using HaishinKit.Mixer.Graphics;
using HaishinKit.Mixer.Screens;
using HaishinKit.Mixer.Video;

namespace HaishinKit.Codecs.MediaFoundation;

internal readonly record struct MfNv12Color(bool FullRange, bool Bt709)
{
    internal static MfNv12Color FromMediaType(uint matrix, uint range, bool requireDirect)
    {
        if (matrix > 2 || range > 2)
            throw new NotSupportedException("Decoded video requires a BT.601, BT.709, or unspecified color matrix and a standard nominal range.");
        if (requireDirect && (matrix == 1 || range == 1))
            throw new NotSupportedException("DXGI direct decode requires limited-range BT.601 NV12.");
        return new(range == 1, matrix == 1);
    }

    internal ScreenFrame Normalize(byte[] pixels, int width, int height)
    {
        if (FullRange || Bt709)
            Nv12Color.ToLimitedBt601(pixels, width, width * height, FullRange, Bt709);
        return new(pixels, width, height);
    }

    // A cropped DXGI picture has already had the AVC display aperture applied.
    // Never expose full-range or BT.709 pixels as a limited-range BT.601 texture.
    internal void Deliver(GpuVideoFrame frame, TimeSpan time, TimeSpan duration,
        GpuVideoDecoderOutput direct, AutomaticVideoDecoder.HostOutput? host)
    {
        if (!FullRange && !Bt709)
        {
            direct(frame, time, duration);
            return;
        }
        if (frame is DxgiNv12Frame texture &&
            texture.Owner.TryNormalize(texture, FullRange, Bt709) is { } converted)
        {
            using (converted) direct(converted, time, duration);
            return;
        }
        var destination = host ?? throw new NotSupportedException("DXGI direct decode cannot fall back to host memory.");
        var pixels = destination.Rent(frame.ByteCount);
        // A failed read already replaced every byte with limited-range black.
        var picture = GpuPlaybackDecoderFactory.ReadPixels(frame, pixels)
            ? Normalize(pixels, frame.Width, frame.Height)
            : new ScreenFrame(pixels, frame.Width, frame.Height);
        destination.Deliver(picture, time, duration);
    }
}
