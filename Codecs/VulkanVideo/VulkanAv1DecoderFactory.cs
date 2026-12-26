using HaishinKit.Streaming;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Mixer.Screens;

namespace HaishinKit.Codecs.VulkanVideo;

/// <summary>Opt-in Vulkan Video AV1 playback for low-overhead temporal units.</summary>
public sealed class VulkanAv1DecoderFactory(bool hlg = false) : IVideoDecoderFactory
{
    internal int? MaximumRetainedBytes { get; init; }
    private readonly Lazy<bool> supported = new(VulkanAv1Decoder.IsSupported);

    public string Identifier => "vulkan-av1";
    public IReadOnlyCollection<VideoStreamCodec> Codecs => [VideoStreamCodec.Av1];

    public bool IsAvailable(VideoStreamCodec codec) =>
        codec == VideoStreamCodec.Av1 && supported.Value;

    public IVideoDecoder Create(VideoStreamCodec codec, VideoDecoderOutput output)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (codec != VideoStreamCodec.Av1)
            throw new NotSupportedException("Vulkan AV1 requires AV1 temporal units.");
#if HAISHINKIT_VULKAN
        if (MaximumRetainedBytes is int budget)
            return GpuPlaybackDecoderFactory.CreatePlayback(output,
                (gpu, host) => (new Decoder(host, hlg, gpu), GpuPlaybackDecoderFactory.MaximumPictures), budget);
#endif
        return new Decoder(output, hlg);
    }

    private sealed class Decoder : ICancellableVideoDecoder
    {
        private readonly VideoDecoderOutput output;
        private readonly AutomaticVideoDecoder.HostOutput host;
        private readonly bool hlg;
        private readonly GpuVideoDecoderOutput? gpu;
        private VulkanAv1Decoder? decoder;

        public Decoder(VideoDecoderOutput output, bool hlg, GpuVideoDecoderOutput? gpu = null)
        {
            if (gpu != null)
            {
                host = new(output);
                this.output = host.Deliver;
            }
            else this.output = output;
            this.hlg = hlg;
            this.gpu = gpu;
            decoder = Open();
        }

        private VulkanAv1Decoder Open()
        {
#if HAISHINKIT_VULKAN
            if (gpu != null) return new VulkanAv1Decoder(hlg, DeliverPicture, host);
#endif
            return new VulkanAv1Decoder(hlg);
        }

        private void DeliverPicture(GpuVideoFrame? image, ScreenFrame? frame, TimeSpan pts)
        {
            var period = duration.Next(pts);
            if (image != null) gpu!(image, pts, period);
            else output(frame!, pts, period);
        }

        private DecodedFrameDuration duration;
        private bool disposed;

        public void Push(ReadOnlySpan<byte> data, TimeSpan presentationTime, TimeSpan? decodeTime = null)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (decoder == null) throw new InvalidOperationException("Reset the Vulkan AV1 decoder before providing input.");
            Deliver(decoder.Decode(data, presentationTime));
        }

        public void Drain() => Drain(default);
        public void Drain(CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (decoder != null) Deliver(decoder.Drain(cancellationToken));
        }

        private void Deliver(IReadOnlyList<VulkanAv1Frame> frames)
        {
            var current = decoder;
            foreach (var frame in frames)
            {
                if (disposed || decoder != current) break; // A previous callback ended this session.
                DeliverPicture(null, frame.Frame, frame.PresentationTime);
            }
        }

        public void Reset()
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            // Release the GPU first. If opening fails, keep input closed until a successful retry.
            decoder?.Dispose();
            decoder = null;
            decoder = Open();
            duration = default;
        }

        public void Dispose()
        {
            disposed = true;
            decoder?.Dispose();
        }
    }
}
