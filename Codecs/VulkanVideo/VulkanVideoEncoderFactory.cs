using System.IO;
using HaishinKit.Streaming;
using HaishinKit.Mixer.Graphics;

namespace HaishinKit.Codecs.VulkanVideo;

/// <summary>Opt-in Vulkan Video encoder. Availability checks open the requested device session.</summary>
public sealed class VulkanVideoEncoderFactory(bool inputBt601 = false) : IVideoEncoderFactory
{
    internal static VulkanVideoEncoderFactory HevcHlg { get; } = new() { Hlg = true };
    private bool Hlg { get; init; }
    public string Identifier => Hlg ? "vulkan-hevc-hlg" : "vulkan";

    public IReadOnlyCollection<VideoStreamCodec> Codecs =>
        Hlg ? [VideoStreamCodec.HevcAnnexB] : [VideoStreamCodec.H264AnnexB, VideoStreamCodec.HevcAnnexB];

    public bool IsAvailable(VideoStreamCodec codec, VideoEncoderSettings settings)
    {
        // The HLG registry must fail on Create if this bridge is missing. Returning
        // false here would let the registry send P010 to a built-in SDR encoder.
        if (Hlg) return codec == VideoStreamCodec.HevcAnnexB;
        try
        {
            using var probe = Create(codec, settings);
            return true;
        }
        catch (Exception ex) when (ex is NotSupportedException or IOException or DllNotFoundException
            or EntryPointNotFoundException or BadImageFormatException)
        {
            return false;
        }
    }

    public IVideoEncoder Create(VideoStreamCodec codec, VideoEncoderSettings settings)
    {
        // A portable net10.0 client can use this factory directly on Windows even
        // when the platform-specific hardware registry is not compiled in.
        if (!Codecs.Contains(codec) || settings.Width is < 16 or > 16384 || settings.Height is < 16 or > 16384 ||
            ((settings.Width | settings.Height) & 1) != 0 || settings.FrameRate is < 1 or > 1000 ||
            settings.Bitrate < 1000 || settings.GopSize is 0 or > int.MaxValue ||
            settings.H264Profile != null && (codec != VideoStreamCodec.H264AnnexB || settings.H264Profile != 100) ||
            settings.H264Level != null || settings.MaxBFrames != 0 ||
            !(OperatingSystem.IsWindows() || OperatingSystem.IsLinux()))
            throw new NotSupportedException($"Vulkan Video is unavailable for {codec} with these settings.");
        if (!VulkanVideoEncoder.IsAvailable())
            throw new NotSupportedException("The Vulkan Video bridge could not be loaded.",
                new DllNotFoundException("hkvulkanvideo"));

        return new Encoder(codec, settings, inputBt601, Hlg);
    }

    // PyroEnc's rate control reset requires a fresh video session. Configure it
    // before the first frame so no previously submitted references are lost.
    private static VulkanVideoEncoder Open(VideoStreamCodec codec, VideoEncoderSettings settings, bool inputBt601, bool hlg)
    {
        var encoder = new VulkanVideoEncoder(codec, settings.Width, settings.Height, settings.FrameRate,
            settings.Bitrate / 1000, inputBt601, hlg);
        try
        {
            if (settings.GopSize is { } gop)
                encoder.Configure(settings.Bitrate / 1000, gop);
            return encoder;
        }
        catch
        {
            encoder.Dispose();
            throw;
        }
    }

    private sealed class Encoder(VideoStreamCodec codec, VideoEncoderSettings settings, bool inputBt601, bool hlg) : IVideoEncoder, IBufferedVideoEncoder
#if HAISHINKIT_VULKAN
        , IGpuVideoEncoder, IBufferedGpuVideoEncoder
#endif
    {
        private VulkanVideoEncoder encoder = Open(codec, settings, inputBt601, hlg);
        private bool disposed, drained;

        private void Check()
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (drained)
                throw new InvalidOperationException("The Vulkan Video encoder is drained.");
        }

        public byte[]? ReadSequenceHeader()
        {
            Check();
            return null; // Parameter sets are included in IDR access units.
        }

        public IReadOnlyList<EncodedSample> Encode(ReadOnlySpan<byte> nv12, long time, long duration)
        {
            Check();
            return [encoder.Encode(nv12, time) with { DecodeTimestamp = time }];
        }

        public void EncodeInto(ReadOnlySpan<byte> nv12, long time, long duration, ref EncodedPacketWriter writer)
        {
            Check();
            encoder.EncodeInto(nv12, time, ref writer, time);
        }

#if HAISHINKIT_VULKAN
        public bool CanEncode(GpuVideoFrame frame) => !disposed && !drained && encoder.CanEncode(frame);

        public IReadOnlyList<EncodedSample> EncodeGpu(GpuVideoFrame frame, long time, long duration)
        {
            EncodedPacketWriter writer = default;
            EncodeGpuInto(frame, time, duration, ref writer);
            return [writer.Single!];
        }

        public void EncodeGpuInto(GpuVideoFrame frame, long time, long duration, ref EncodedPacketWriter writer)
        {
            Check();
            encoder.EncodeGpuInto(frame, time, ref writer);
        }
#endif

        public IReadOnlyList<EncodedSample> Drain()
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            drained = true;
            return []; // Encoding is synchronous.
        }

        public int SetTargetBitrate(int bitrate)
        {
            Check();
            ArgumentOutOfRangeException.ThrowIfLessThan(bitrate, 1000);
            // Keep the current stream usable if the driver rejects the replacement.
            var replacement = Open(codec, settings with { Bitrate = bitrate }, inputBt601, hlg);
            var previous = encoder;
            encoder = replacement;
            previous.Dispose();
            return bitrate / 1000 * 1000;
        }

        public void RequestKeyFrame()
        {
            Check();
            encoder.RequestKeyFrame();
        }

        public void Dispose()
        {
            disposed = true;
            encoder.Dispose();
        }
    }
}
