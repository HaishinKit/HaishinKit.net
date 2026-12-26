using HaishinKit.Mixer.Graphics;
using HaishinKit.Streaming;

namespace HaishinKit.Codecs.Aom;

internal sealed class AomHlgEncoderFactory : IVideoEncoderFactory
{
    // Preserve the original registry identifier for callers that select this encoder by name.
    public string Identifier => "vulkan-av1-hlg-scene";
    public IReadOnlyCollection<VideoStreamCodec> Codecs => [VideoStreamCodec.Av1];
    public bool IsAvailable(VideoStreamCodec codec, VideoEncoderSettings settings) => codec == VideoStreamCodec.Av1;
    public IVideoEncoder Create(VideoStreamCodec codec, VideoEncoderSettings settings) => new Av1Encoder(settings);

    static Av1HlgVideoEncoder CreateAv1(VideoEncoderSettings settings) =>
        new(settings.Width, settings.Height, settings.FrameRate, settings.Bitrate, settings.GopSize);

    static byte[] ProbeAv1Header(VideoEncoderSettings settings)
    {
        // RTMP needs the Main10 configuration before the first packet. Keep the
        // probe picture out of the reference frames of the publishing encoder.
        using var probe = CreateAv1(settings);
        var key = probe.Encode(HlgVideoOutput.BlackFrame(settings), 0, TimeSpan.TicksPerSecond / settings.FrameRate)
            .First(packet => packet.IsKeyFrame == true);
        return probe.GetRtmpVideoFormat(key).DecoderConfiguration.ToArray();
    }

    sealed class Av1Encoder : IVideoEncoder, IBufferedVideoEncoder, IEncoderTargetBitrate
    {
        readonly Av1HlgVideoEncoder encoder;
        byte[]? header;

        public Av1Encoder(VideoEncoderSettings settings)
        {
            if (settings.GopSize is 0 or > int.MaxValue)
                throw new ArgumentOutOfRangeException(nameof(settings.GopSize));
            header = ProbeAv1Header(settings);
            encoder = CreateAv1(settings);
        }

        public byte[] ReadSequenceHeader() => header ?? throw new ObjectDisposedException(nameof(Av1Encoder));
        public IReadOnlyList<EncodedSample> Encode(ReadOnlySpan<byte> pixels, long time, long duration) =>
            encoder.Encode(pixels, time, duration);

        public void EncodeInto(ReadOnlySpan<byte> pixels, long time, long duration, ref EncodedPacketWriter writer) =>
            encoder.EncodeInto(pixels, time, duration, ref writer);
        public IReadOnlyList<EncodedSample> Drain() => encoder.Drain();
        public void RequestKeyFrame() => encoder.RequestKeyFrame();
        public int TargetBitrate => encoder.TargetBitrate;
        public int SetTargetBitrate(int bitrate) => encoder.SetTargetBitrate(bitrate);
        public void Dispose()
        {
            header = null;
            encoder.Dispose();
        }
    }
}
