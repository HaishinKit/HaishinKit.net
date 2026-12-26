using HaishinKit.Mixer.Graphics;

namespace HaishinKit.Codecs.MediaFoundation;

public sealed partial class MediaFoundationDxgiVideoCodec : IGpuVideoEncoder
{
    public bool CanEncode(GpuVideoFrame frame) =>
        !input.Drained && transform is { Pointer: not 0 } && device is { DevicePointer: not 0 } &&
        (hlgSamples == null ? frame is DxgiNv12Frame : frame is DxgiP010Frame) &&
        frame is DxgiVideoFrame { Pointer: not 0 } texture && ReferenceEquals(texture.Owner, device) &&
        texture.Width == width && texture.Height == height;

    public IReadOnlyList<EncodedSample> EncodeGpu(GpuVideoFrame frame, long time, long duration)
    {
        if (frame is not DxgiVideoFrame texture)
            throw new ArgumentException("Expected a DXGI texture.", nameof(frame));
        EncodedPacketWriter writer = default;
        EncodeInto(texture, time, duration, ref writer);
        return writer.Owned;
    }

    /// <summary>Encodes a DXGI surface on this encoder's D3D11 device without a CPU readback.</summary>
    public IReadOnlyList<EncodedSample> EncodeSurface(VideoSurface surface, long time, long duration)
    {
        if (device == null || !surface.IsOnDevice(device))
            throw new ArgumentException("Expected a live DXGI surface on the encoder device.", nameof(surface));
        return Encode(surface.Texture!, time, duration);
    }
}
