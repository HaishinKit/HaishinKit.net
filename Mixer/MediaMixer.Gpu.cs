using System.Buffers;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Mixer.Video;

namespace HaishinKit.Mixer;

public sealed partial class MediaMixer
{
    /// <summary>Passes a decoded NV12 image to compatible outputs. Other outputs share one readback.</summary>
    /// <returns>The number of outputs that accepted the GPU frame.</returns>
    public int DeliverGpuVideo(GpuVideoFrame frame, TimeSpan presentationTime, Span<byte> fallback)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (frame.Width != Width || frame.Height != Height || frame.Format != VideoLayerFormat.Nv12Bt601)
            throw new ArgumentException("Expected a canvas-sized BT.601 NV12 image.", nameof(frame));
        bool copied = false;
        int direct = 0;
        var receivers = outputs.Snapshot;
        foreach (var output in receivers)
        {
            if (output is IGpuVideoOutput gpu)
            {
                var result = gpu.SubmitGpuVideo(presentationTime, frame);
                if (result == GpuVideoSubmission.Accepted) direct++;
                if (result != GpuVideoSubmission.Readback) continue;
            }
            if (!copied)
            {
                if (fallback.Length < VideoFrameBytes || !frame.TryCopyTo(fallback[..VideoFrameBytes]))
                    throw new NotSupportedException("This output requires one readable NV12 frame.");
                copied = true;
            }
            output.OnVideo(presentationTime, fallback[..VideoFrameBytes], Width, Height);
        }
        VideoOutputTracks.Deliver(receivers, presentationTime);
        return direct;
    }

    /// <summary>Mixes synchronous decoded layers. A single opaque canvas-sized image needs no GPU dispatch.
    /// For unsupported scenes the input frames must allow readback. Output errors are never retried.</summary>
    public int MixGpuVideo(ReadOnlySpan<GpuVideoLayer> layers, byte[] fallback, TimeSpan presentationTime)
    {
        ArgumentNullException.ThrowIfNull(fallback);
        if (fallback.Length != VideoFrameBytes) throw new ArgumentException("Invalid fallback size.", nameof(fallback));
        foreach (ref readonly var layer in layers)
        {
            if (layer.Frame is not { Format: VideoLayerFormat.Nv12Bt601 } ||
                !layer.IsValid(hlg: false))
                throw new ArgumentException("Expected even BT.601 NV12 layers.", nameof(layers));
        }
        if (layers.Length == 1 && layers[0] is { X: 0, Y: 0, Opacity: 255, HasMask: false } source &&
            source.Frame.Width == Width && source.Frame.Height == Height &&
            source.DrawWidth == Width && source.DrawHeight == Height)
            return DeliverGpuVideo(source.Frame, presentationTime, fallback);

        var composite = videoCompositor switch
        {
            VideoCompositor { IsHlg: false } owner => owner.TryComposeGpu(Width, Height, layers),
            _ when useDefaultCompositor => VideoCompositor.ComposeNative(Width, Height, layers),
            _ => null // Respect the caller's compositor, including explicit NV12 or Vulkan.
        };
        // Consumer exceptions must never cause the same frame to be delivered twice.
        if (composite != null)
            using (composite) return DeliverGpuVideo(composite, presentationTime, fallback);

        var staging = ArrayPool<VideoLayer>.Shared.Rent(layers.Length);
        int count = 0;
        try
        {
            foreach (ref readonly var layer in layers)
            {
                var frame = layer.Frame;
                var data = ArrayPool<byte>.Shared.Rent(frame.ByteCount);
                staging[count++] = new(data.AsMemory(0, frame.ByteCount), frame.Width, frame.Height,
                    layer.X, layer.Y, layer.DrawWidth, layer.DrawHeight, layer.Opacity, layer.Alpha)
                    { Format = layer.Format, CornerRadius = layer.CornerRadius, ClipSize = layer.ClipSize };
                if (!frame.TryCopyTo(data.AsSpan(0, frame.ByteCount)))
                    throw new NotSupportedException("This composition requires a readable input.");
            }
            MixVideo(staging.AsSpan(0, count), fallback, presentationTime);
            return 0;
        }
        finally
        {
            for (int i = 0; i < count; i++)
                if (System.Runtime.InteropServices.MemoryMarshal.TryGetArray(staging[i].Pixels, out var segment))
                    ArrayPool<byte>.Shared.Return(segment.Array!);
            ArrayPool<VideoLayer>.Shared.Return(staging, clearArray: true);
        }
    }
}
