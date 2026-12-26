using static HaishinKit.Codecs.Vpx.VpxDecoderNative;
using HaishinKit.Streaming;
using HaishinKit.Playback;

namespace HaishinKit.Codecs.Vpx;

internal sealed unsafe class VpxPlaybackDecoder : IVideoDecoder, IRtmpPlaybackDecoder
{
    private SoftwareSdrOutput sdr;
    private (bool FullRange, bool Bt709)? vp8Color;
    private readonly bool vp8;
    private nint decoder;
    private SoftwareDecoderInput input;
    private DecodedFrameDuration duration;
    private bool useLegacyReader;
    public bool RtmpPlayback { get; set; }

    public VpxPlaybackDecoder(VideoDecoderOutput output, bool vp8)
    {
        sdr = new(output);
        this.vp8 = vp8;
        useLegacyReader = vp8 && !OperatingSystem.IsMacOS();
        decoder = CreateDecoder();
    }

    public void BindRtmpOutput(DecodedMediaPlayback playback, (bool FullRange, bool Bt709)? vp8Color)
    {
        sdr = new(playback.QueueVideo);
        this.vp8Color = vp8Color;
    }

    private nint CreateDecoder()
    {
        nint handle = hkvpx_decoder_create(vp8 ? 1 : 0);
        return handle != 0 ? handle : throw new IOException("Unable to initialize the libvpx decoder.");
    }

    public void Push(ReadOnlySpan<byte> data, TimeSpan pts, TimeSpan? decodeTime = null)
    {
        input.EnsureActive(this);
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
            int result = NextFrame(planes, strides, out int width, out int height, out int fullRange, out int bt709);
            if (result == 0)
                return;
            if (result < 0 || width < 1 || height < 1 || (!RtmpPlayback && ((width | height) & 1) != 0))
                throw new NotSupportedException("VP8/VP9 playback requires 8-bit 4:2:0 frames within decoder limits and a BT.601, BT.709 or unspecified matrix.");

            // VP8 uses the sequence's vpcC. VP9 always uses the picture's own flags.
            var (full, useBt709) = vp8Color ?? (fullRange != 0, bt709 != 0);
            sdr.Deliver(sdr.Pack420(width, height, planes, strides, full, useBt709), pts, duration.Next(pts));
        }
    }

    private int NextFrame(byte** planes, int* strides, out int width, out int height, out int fullRange, out int bt709)
    {
        if (!useLegacyReader)
        {
            try { return hkvpx_decoder_next_frame(decoder, out width, out height, planes, strides, out fullRange, out bt709); }
            catch (EntryPointNotFoundException) when (!RtmpPlayback && !OperatingSystem.IsMacOS())
            {
                // Older Windows/Linux bridges supported direct and WHEP playback without color metadata.
                // Only a missing export is safe to retry. A native error already consumed the image.
                useLegacyReader = true;
            }
        }
        fullRange = bt709 = 0;
        return hkvpx_decoder_next(decoder, out width, out height, planes, strides);
    }

    public void Reset()
    {
        input.EnsureOpen(this);
        nint replacement = CreateDecoder();
        hkvpx_decoder_destroy(decoder);
        decoder = replacement;
        duration = default;
        input = default;
    }

    public void Drain() => input.BeginDrain(this); // Push consumed all displayable frames.

    public void Dispose()
    {
        if (!input.TryDispose())
            return;
        hkvpx_decoder_destroy(decoder);
        decoder = 0;
    }
}
