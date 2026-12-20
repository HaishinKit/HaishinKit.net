using static HaishinKit.Codecs.Vpx.VpxDecoderNative;
using HaishinKit.Streaming;
using HaishinKit.Mixer.Screens;

namespace HaishinKit.Codecs.Vpx;

internal sealed unsafe class VpxPlaybackDecoder : IVideoDecoder, IRtmpPlaybackDecoder
{
    private readonly VideoDecoderOutput output;
    private readonly bool vp8;
    private nint decoder;
    public bool RtmpPlayback { get; set; }

    public VpxPlaybackDecoder(VideoDecoderOutput output, bool vp8)
    {
        this.output = output;
        this.vp8 = vp8;
        decoder = CreateDecoder();
    }

    private nint CreateDecoder()
    {
        nint handle = hkvpx_decoder_create(vp8 ? 1 : 0);
        return handle != 0 ? handle : throw new IOException("Unable to initialize the libvpx decoder.");
    }

    public void Push(ReadOnlySpan<byte> data, TimeSpan pts, TimeSpan? decodeTime = null)
    {
        ObjectDisposedException.ThrowIf(decoder == 0, this);
        fixed (byte* packet = data)
        {
            int error = hkvpx_decoder_push(decoder, packet, (uint)data.Length);
            if (error == -1)
                throw new NotSupportedException("VP8/VP9 coded frame exceeds decoder limits.");
            if (error != 0)
                throw new InvalidDataException($"Video decoding failed ({error}).");
        }

        byte** planes = stackalloc byte*[3];
        int* strides = stackalloc int[3];
        var current = decoder;
        while (decoder == current)
        {
            int fullRange = 0, bt709 = 0, width, height;
            int result = OperatingSystem.IsMacOS() || (RtmpPlayback && !vp8)
                ? hkvpx_decoder_next_frame(decoder, out width, out height, planes, strides, out fullRange, out bt709)
                : hkvpx_decoder_next(decoder, out width, out height, planes, strides);
            if (result == 0)
                return;
            if (result < 0 || width < 1 || height < 1 || (!RtmpPlayback && ((width | height) & 1) != 0))
                throw new NotSupportedException("VP8/VP9 playback requires 8-bit 4:2:0 frames within decoder limits.");

            output(Mixer.Video.Nv12Color.Pack420(width, height, planes, strides, fullRange != 0, bt709 != 0),
                pts, TimeSpan.FromTicks(333333));
        }
    }

    public void Reset()
    {
        ObjectDisposedException.ThrowIf(decoder == 0, this);
        nint replacement = CreateDecoder();
        hkvpx_decoder_destroy(decoder);
        decoder = replacement;
    }

    public void Drain() => ObjectDisposedException.ThrowIf(decoder == 0, this);

    public void Dispose()
    {
        if (decoder == 0)
            return;
        hkvpx_decoder_destroy(decoder);
        decoder = 0;
    }
}
