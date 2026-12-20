using HaishinKit.Mixer.Screens;
using HaishinKit.Streaming;

namespace HaishinKit.Codecs.OpenH264;

internal sealed class OpenH264VideoDecoderFactory : IVideoDecoderFactory
{
    public string Identifier => "openh264";
    public IReadOnlyCollection<VideoStreamCodec> Codecs => [VideoStreamCodec.H264AnnexB];

    // Keep native loading on the P/Invoke path so application DLL resolvers still work.
    public bool IsAvailable(VideoStreamCodec codec) =>
        codec == VideoStreamCodec.H264AnnexB && OperatingSystem.IsLinux();

    public IVideoDecoder Create(VideoStreamCodec codec, VideoDecoderOutput output) => new Decoder(output, HaishinKit.Playback.DecodedMediaPlayback.Receiver(output));

    private sealed class Decoder(VideoDecoderOutput output, HaishinKit.Playback.DecodedMediaPlayback? receiver) : IVideoDecoder
    {
        private static readonly TimeSpan FallbackDuration = TimeSpan.FromSeconds(1.0 / 30);
        private readonly OpenH264Decoder decoder = new(receiver);
        private TimeSpan? previousPosition;

        public void Push(ReadOnlySpan<byte> data, TimeSpan presentationTime, TimeSpan? decodeTime = null)
        {
            if (decoder.Decode(data, presentationTime) is { } decoded)
                Queue(decoded.Frame, decoded.Position);
        }

        private void Queue(ScreenFrame frame, TimeSpan position)
        {
            var duration = position - previousPosition.GetValueOrDefault(position);
            previousPosition = position;
            if (duration <= TimeSpan.Zero || duration > TimeSpan.FromMilliseconds(250))
                duration = FallbackDuration;
            if (receiver != null) receiver.AddOwnedVideo(frame, position, duration);
            else output(frame, position, duration);
        }

        public void Reset()
        {
            decoder.Reset();
            previousPosition = null;
        }

        public void Drain() => decoder.Drain(Queue);
        public void Dispose() => decoder.Dispose();
    }
}
