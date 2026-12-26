using System.Buffers;
using System.Runtime.CompilerServices;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Mixer.Video;

namespace HaishinKit.Mixer;

public sealed partial class MediaMixer
{
    /// <summary>Passes a decoded NV12 image to compatible outputs. Other outputs share one readback.</summary>
    /// <returns>The number of outputs that accepted the GPU frame.</returns>
    public int DeliverGpuVideo(GpuVideoFrame frame, TimeSpan presentationTime, Span<byte> fallback) =>
        DeliverGpuVideo(frame, presentationTime, fallback, null);

    private int DeliverGpuVideo(GpuVideoFrame frame, TimeSpan presentationTime, Span<byte> fallback, long? frameIndex,
        ReadOnlySpan<VideoLayer> opaqueForeground = default)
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
                if (result == GpuVideoSubmission.Accepted)
                {
                    Interlocked.Increment(ref GpuVideoCounters.MixerDirectSubmissions);
                    direct++;
                }
                if (result != GpuVideoSubmission.Readback) continue;
            }
            if (!copied)
            {
                if (!opaqueForeground.IsEmpty)
                {
                    // Preserve the packed compositor's cached readback and black fallback.
                    var layer = opaqueForeground[0];
                    try { GpuPlaybackDecoderFactory.CopyPixels(layer, fallback); }
                    catch (ObjectDisposedException) when (GpuPlaybackDecoderFactory.IsExpiredPreview(layer.Pixels))
                    {
                        // An earlier output released the borrowed source. We still own the preview.
                        GpuPlaybackDecoderFactory.ReadPixels(frame, fallback);
                    }
                }
                else if (fallback.Length < VideoFrameBytes || !frame.TryCopyTo(fallback[..VideoFrameBytes]))
                    throw new NotSupportedException("This output requires one readable NV12 frame.");
                Interlocked.Increment(ref GpuVideoCounters.MixerOutputReadbacks);
                copied = true;
            }
            output.OnVideo(presentationTime, fallback[..VideoFrameBytes], Width, Height);
        }
        VideoOutputTracks.Deliver(receivers, presentationTime, frameIndex);
        return direct;
    }

    private GpuVideoFrame? TryNativePreview(ReadOnlySpan<VideoLayer> layers)
    {
        if (layers.IsEmpty || !(useDefaultCompositor || videoCompositor is Nv12Compositor or VideoCompositor { IsHlg: false, Mode: VideoCompositorMode.Auto }))
            return null;
        // Transfer the decoder reference directly. No layer array or second retain is needed.
        if (layers.Length == 1 && layers[0].Format == VideoLayerFormat.Nv12Bt601 && layers[0].IsOpaqueCanvas(Width, Height))
            return GpuPlaybackDecoderFactory.Retain(layers[0]);
        // Match MixGpuVideo: explicit NV12 composition must stay on the CPU.
        if (!useDefaultCompositor && videoCompositor is Nv12Compositor) return null;
        var storage = ArrayPool<GpuVideoLayer>.Shared.Rent(layers.Length);
        try
        {
            using var inputs = new OwnedGpuLayers(layers, storage);
            for (int i = 0; i < layers.Length; i++)
                if (layers[i].Format != VideoLayerFormat.Nv12Bt601 || !inputs.TryRetain(i)) return null;
            return videoCompositor is VideoCompositor owner
                ? owner.TryComposeGpu(Width, Height, inputs.Layers)
                : VideoCompositor.ComposeNative(Width, Height, inputs.Layers);
        }
        finally { ArrayPool<GpuVideoLayer>.Shared.Return(storage, clearArray: true); }
    }

    /// <summary>Mixes synchronous decoded layers. A single opaque canvas-sized image needs no GPU dispatch.
    /// Packed composition requires readable inputs. The built-in NV12 CPU path reads each visible
    /// frame reference once per call. Output errors are never retried.</summary>
    public int MixGpuVideo(ReadOnlySpan<GpuVideoLayer> layers, byte[] fallback, TimeSpan presentationTime) =>
        MixGpuVideo(layers, fallback, presentationTime, out _);

    /// <summary>Mixes decoded NV12 layers and reports why this scene required packed input.
    /// A null diagnostic means direct handoff, native composition or an empty scene.
    /// Individual outputs can still request a readback. Input references remain borrowed.</summary>
    /// <returns>The number of outputs accepting a native image.</returns>
    public int MixGpuVideo(ReadOnlySpan<GpuVideoLayer> layers, byte[] fallback, TimeSpan presentationTime,
        out GpuVideoDiagnostic? diagnostic)
    {
        ArgumentNullException.ThrowIfNull(fallback);
        if (fallback.Length != VideoFrameBytes) throw new ArgumentException("Invalid fallback size.", nameof(fallback));
        foreach (ref readonly var layer in layers)
        {
            if (layer.Frame is not { Format: VideoLayerFormat.Nv12Bt601 } ||
                !layer.IsValid(hlg: false))
                throw new ArgumentException("Expected even BT.601 NV12 layers.", nameof(layers));
        }
        diagnostic = null;
        if (layers.Length == 1 && layers[0].IsOpaqueCanvas(Width, Height))
        {
            Interlocked.Increment(ref GpuVideoCounters.MixerPassthroughFrames);
            return DeliverGpuVideo(layers[0].Frame, presentationTime, fallback);
        }

        GpuVideoFrame? composite = null;
        if (!layers.IsEmpty)
        {
            if (videoCompositor is VideoCompositor { IsHlg: false } owner)
                composite = owner.TryComposeGpu(Width, Height, layers, out diagnostic);
            else if (useDefaultCompositor)
                composite = VideoCompositor.ComposeNative(Width, Height, layers, out diagnostic);
            else diagnostic = VideoCompositor.PackedInputRequired;
        }
        // Consumer exceptions must never cause the same frame to be delivered twice.
        if (composite != null)
        {
            Interlocked.Increment(ref GpuVideoCounters.MixerComposedFrames);
            using (composite) return DeliverGpuVideo(composite, presentationTime, fallback);
        }

        // Only the built-in CPU path guarantees NV12 visibility and read-only pixel sharing.
        bool cpu = videoCompositor is Nv12Compositor or VideoCompositor { IsHlg: false, ActiveMode: VideoCompositorMode.Cpu };
        if (cpu)
        {
            int first = 0;
            for (int i = 0; i < layers.Length; i++)
            {
                ref readonly var layer = ref layers[i];
                // Even a skipped mask must not overlap the destination.
                if (!layer.Alpha.IsEmpty) Nv12Compositor.ValidateBuffers(default, layer.Alpha, fallback);
                if (layer.IsOpaqueCanvas(Width, Height)) first = i;
            }
            layers = layers[first..];
        }

        var staging = ArrayPool<VideoLayer>.Shared.Rent(layers.Length);
        try
        {
            using var copies = new GpuInputCopies(layers.Length, share: cpu);
            int count = 0;
            foreach (ref readonly var layer in layers)
            {
                var frame = layer.Frame;
                var packed = new VideoLayer(default, frame.Width, frame.Height,
                    layer.X, layer.Y, layer.DrawWidth, layer.DrawHeight, layer.Opacity, layer.Alpha)
                    { Format = layer.Format, CornerRadius = layer.CornerRadius, ClipSize = layer.ClipSize };
                if (cpu && !Nv12Compositor.TryGetDrawBounds(packed, Width, Height, out _)) continue;
                staging[count++] = packed with { Pixels = copies.Read(frame) };
            }
            if (!layers.IsEmpty) Interlocked.Increment(ref GpuVideoCounters.MixerCompositionFallbacks);
            MixVideo(staging.AsSpan(0, count), fallback, presentationTime);
            return 0;
        }
        finally { ArrayPool<VideoLayer>.Shared.Return(staging, clearArray: true); }
    }

    // Own each rental once, independently of how many placements borrow its pixels.
    private ref struct GpuInputCopies(int capacity, bool share)
    {
        private (GpuVideoFrame Frame, byte[] Pixels)[]? copies;
        private int next;

        public ReadOnlyMemory<byte> Read(GpuVideoFrame frame)
        {
            // For large scenes use the rental itself as a half-full identity hash table.
            // Small scenes scan from zero, avoiding a hash for each decoder reference.
            bool indexed = share && capacity > 16;
            if (copies == null)
            {
                copies = ArrayPool<(GpuVideoFrame, byte[])>.Shared.Rent(indexed ? checked(capacity * 2) : capacity);
                Array.Clear(copies);
            }
            int slot;
            if (!share) slot = next++;
            else
            {
                slot = indexed ? (int)((uint)RuntimeHelpers.GetHashCode(frame) % (uint)copies.Length) : 0;
                while (copies[slot].Frame != null)
                {
                    if (ReferenceEquals(copies[slot].Frame, frame))
                        return copies[slot].Pixels.AsMemory(0, frame.ByteCount);
                    if (++slot == copies.Length) slot = 0;
                }
            }
            var data = ArrayPool<byte>.Shared.Rent(frame.ByteCount);
            copies[slot] = (frame, data);
            if (!frame.TryCopyTo(data.AsSpan(0, frame.ByteCount)))
                throw new NotSupportedException("This composition requires a readable input.");
            return data.AsMemory(0, frame.ByteCount);
        }

        public void Dispose()
        {
            if (copies == null) return;
            foreach (var copy in copies)
                if (copy.Pixels != null) ArrayPool<byte>.Shared.Return(copy.Pixels);
            ArrayPool<(GpuVideoFrame, byte[])>.Shared.Return(copies, clearArray: true);
        }
    }
}
