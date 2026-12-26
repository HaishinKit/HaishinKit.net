using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using HaishinKit.Mixer.Screens;
using HaishinKit.Mixer.Video;

namespace HaishinKit.Codecs;

internal readonly struct P010Hlg
{
    private readonly Func<int, byte[]>? rent;
    internal readonly VideoDecoderOutput Deliver;

    internal P010Hlg(VideoDecoderOutput output)
    {
        // Resolve both operations before decoding. Never retry an output callback.
        try { (rent, Deliver) = BindOutput(output); }
        catch (Exception error) when (error is MissingMethodException or TypeLoadException)
        {
            // Older base assemblies cannot lend pictures to software decoders.
            Deliver = output;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (Func<int, byte[]>, VideoDecoderOutput) BindOutput(VideoDecoderOutput output)
    {
        // HostOutput checks the exact single-cast callback before transferring ownership.
        var host = new AutomaticVideoDecoder.HostOutput(output);
        return (host.Rent, host.Deliver);
    }

    // Copy borrowed, low-aligned 10-bit planes with byte strides into a retained
    // P010 frame. AV1 can require edge padding. HEVC validates even sizes first.
    internal unsafe ScreenFrame Pack420(int width, int height, byte** planes, int* strides)
    {
        int w = checked(width + (width & 1)), h = checked(height + (height & 1));
        int length = checked(w * h * 3);
        byte[] pixels = rent?.Invoke(length) ?? new byte[length];
        var samples = MemoryMarshal.Cast<byte, ushort>(pixels.AsSpan());
        for (int y = 0; y < h; y++)
        {
            var source = (ushort*)(planes[0] + Math.Min(y, height - 1) * strides[0]);
            var row = samples.Slice(y * w, w);
            for (int x = 0; x < width; x++) row[x] = (ushort)(source[x] << 6);
            if (w != width) row[width] = row[width - 1];
        }
        for (int y = 0; y < h / 2; y++)
        {
            var u = (ushort*)(planes[1] + y * strides[1]);
            var v = (ushort*)(planes[2] + y * strides[2]);
            var row = samples.Slice((h + y) * w, w);
            for (int x = 0; x < w / 2; x++)
            {
                row[2 * x] = (ushort)(u[x] << 6);
                row[2 * x + 1] = (ushort)(v[x] << 6);
            }
        }
        return new ScreenFrame(pixels, w, h) { Format = VideoLayerFormat.P010HlgBt2020 };
    }
}
