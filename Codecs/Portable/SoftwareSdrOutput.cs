using System.Runtime.CompilerServices;
using HaishinKit.Mixer.Screens;
using HaishinKit.Mixer.Video;

namespace HaishinKit.Codecs;

// Resolve packing and delivery together before decoding. A callback can retain its
// picture or throw, so neither operation may be retried on a different route.
internal readonly unsafe struct SoftwareSdrOutput
{
    internal delegate ScreenFrame PackPicture(int width, int height, byte** planes, int* strides,
        bool fullRange, bool bt709);
    internal readonly PackPicture Pack420;
    internal readonly VideoDecoderOutput Deliver;

    internal SoftwareSdrOutput(VideoDecoderOutput output)
    {
        try { (Pack420, Deliver) = BindOutput(output); }
        catch (Exception error) when (error is MissingMethodException or TypeLoadException)
        {
            // Older base assemblies lack HostOutput or its 4:2:0 packer.
            Pack420 = Nv12Color.Pack420;
            Deliver = output;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (PackPicture, VideoDecoderOutput) BindOutput(VideoDecoderOutput output)
    {
        // VideoToolbox AV1 can fall back to libaom behind the GPU adapter.
        // HostOutput checks both direct and adapted single-cast playback callbacks.
        var host = new AutomaticVideoDecoder.HostOutput(output);
        return (host.Pack420, host.Deliver);
    }
}
