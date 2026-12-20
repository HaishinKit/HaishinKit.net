using HaishinKit.Mixer.Graphics;
using HaishinKit.Mixer.Screens;
using HaishinKit.Streaming;

namespace HaishinKit.Codecs.MediaFoundation;

// Selection is strict about the decoder. A matching MFT may still deliver a
// system-memory picture or refuse to export an individual D3D11 surface.
internal sealed class MediaFoundationHlgDecoderFactory(VideoStreamCodec selected, DxgiVideoDevice? device = null) : IVideoDecoderFactory
{
    public string Identifier => selected == VideoStreamCodec.Av1
        ? "media-foundation-av1-hlg" : "media-foundation-hevc-hlg";
    public IReadOnlyCollection<VideoStreamCodec> Codecs => [selected];

    public bool IsAvailable(VideoStreamCodec codec)
    {
        if (!OperatingSystem.IsWindows() || codec != selected) return false;
        try
        {
            using var decoder = Create(codec, static (_, _, _) => { });
            return true;
        }
        catch (Exception error) when (GpuVideoCapabilities.Recoverable(error)) { return false; }
    }

    public IVideoDecoder Create(VideoStreamCodec codec, VideoDecoderOutput output)
    {
        if (codec != selected) throw new NotSupportedException($"Expected {selected}.");
        ArgumentNullException.ThrowIfNull(output);
        return new HlgP010Decoder(device, (frame, pts, duration) =>
        {
            var pixels = GC.AllocateUninitializedArray<byte>(frame.ByteCount);
            if (!frame.TryCopyTo(pixels)) throw new IOException("Failed to read the Media Foundation P010 surface.");
            output(new ScreenFrame(pixels, frame.Width, frame.Height) { Format = frame.Format }, pts, duration);
        }, output, selected);
    }

    internal IVideoDecoder CreatePlayback(VideoDecoderOutput output, int maximumRetainedBytes) =>
        GpuPlaybackDecoderFactory.CreatePlayback(output, (gpu, host) =>
            (new HlgP010Decoder(device, gpu, host, selected), GpuPlaybackDecoderFactory.MaximumPictures),
            maximumRetainedBytes);
}
