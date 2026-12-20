using HaishinKit.Interop.MediaFoundation;
using HaishinKit.Streaming;

namespace HaishinKit.Codecs.MediaFoundation;

internal sealed class MediaFoundationVideoDecoderFactory : IVideoDecoderFactory
{
    public string Identifier => "media-foundation";
    public IReadOnlyCollection<VideoStreamCodec> Codecs => [VideoStreamCodec.H264AnnexB, VideoStreamCodec.HevcAnnexB];

    public bool IsAvailable(VideoStreamCodec codec) =>
        OperatingSystem.IsWindows() && codec is VideoStreamCodec.H264AnnexB or VideoStreamCodec.HevcAnnexB;

    public IVideoDecoder Create(VideoStreamCodec codec, VideoDecoderOutput output)
    {
        var decoder = new Decoder(output, codec == VideoStreamCodec.HevcAnnexB);
        try
        {
            decoder.Initialize();
            return decoder;
        }
        catch { decoder.Dispose(); throw; }
    }

    private sealed class Decoder(VideoDecoderOutput output, bool hevc) : IVideoDecoder
    {
        private readonly MediaFoundationRuntime runtime = new();
        private readonly H264PlaybackDecoder decoder = new(null, hevc: hevc, output: output);

        internal void Initialize() => decoder.Initialize();

        public void Push(ReadOnlySpan<byte> data, TimeSpan presentationTime, TimeSpan? decodeTime = null) =>
            decoder.Push(data, presentationTime, dts: decodeTime);

        public void Reset() => decoder.Reset(requireIdr: !hevc);
        public void Drain() => decoder.Drain();

        public void Dispose()
        {
            decoder.Dispose();
            runtime.Dispose();
        }
    }
}
