using System.Buffers;
using System.Reflection;
using System.Runtime.InteropServices;
using HaishinKit.Codecs;
using HaishinKit.Codecs.Aom;
using HaishinKit.Mixer.Screens;
using HaishinKit.Mixer.Video;
using HaishinKit.Streaming;

internal static unsafe class P010PackingCheck
{
    const BindingFlags Static = BindingFlags.NonPublic | BindingFlags.Static;
    const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Instance;
    static readonly Type Sink = typeof(VideoCodec).Assembly.GetType("HaishinKit.Playback.DecodedMediaPlayback", true)!;
    delegate ScreenFrame Pack(int width, int height, byte** planes, int* strides);

    internal static void Run()
    {
        ushort[] even = [64, 65, 66, 67, 200, 201, 202, 203, 510, 511, 512, 513, 937, 938, 939, 940];
        Check(typeof(AomHlgDecoder), 4, 4, even);
        Check(typeof(AomHlgDecoder), 3, 4, [64, 65, 66, 66, 200, 201, 202, 202, 510, 511, 512, 512, 937, 938, 939, 939]);
        Check(typeof(AomHlgDecoder), 4, 3, [64, 65, 66, 67, 200, 201, 202, 203, 510, 511, 512, 513, 510, 511, 512, 513]);
        Check(typeof(AomHlgDecoder), 3, 3, [64, 65, 66, 66, 200, 201, 202, 202, 510, 511, 512, 512, 510, 511, 512, 512]);
        CheckOutput(typeof(AomHlgDecoder), 31, 17);
        CheckValidation();
#if !WINDOWS
        Check(typeof(De265Codec), 4, 4, even);
        CheckOutput(typeof(De265Codec), 32, 18);
        var decoder = typeof(De265Codec).Assembly.GetType("HaishinKit.Codecs.LinuxVideo+Decoder", true)!;
        var supports = decoder.GetMethod("SupportsLayout", Static)!;
        bool Accepts(int w, int h, int y, int u, int v) =>
            supports.Invoke(null, [VideoStreamCodec.HevcAnnexB, true, w, h, y, u, v]) is true;
        if (!Accepts(4, 4, 8, 4, 4) || Accepts(3, 4, 8, 4, 4) || Accepts(4, 3, 8, 4, 4) ||
            Accepts(4, 4, 7, 4, 4) || Accepts(4, 4, 8, 3, 4) || Accepts(4, 4, 8, 4, 3))
            throw new IOException("Unexpected HEVC HLG layout acceptance.");
#endif
        Console.WriteLine("PASS software HLG P010 layout, byte strides, padding and retained pixels.");
    }

    static (Pack Pack, VideoDecoderOutput Deliver) Bind(Type provider, VideoDecoderOutput output)
    {
        var type = provider.Assembly.GetType("HaishinKit.Codecs.P010Hlg", true)!;
        var instance = Activator.CreateInstance(type, Hidden, null, [output], null)!;
        return (type.GetMethod("Pack420", Hidden)!.CreateDelegate<Pack>(instance),
            (VideoDecoderOutput)type.GetField("Deliver", Hidden)!.GetValue(instance)!);
    }

    static void Check(Type provider, int width, int height, ushort[] luma)
    {
        var (pack, _) = Bind(provider, static (_, _, _) => { });
        ushort* y = stackalloc ushort[] { 64, 65, 66, 67, 0, 200, 201, 202, 203, 0, 510, 511, 512, 513, 0, 937, 938, 939, 940, 0 };
        ushort* u = stackalloc ushort[] { 64, 256, 0, 511, 512, 0 };
        ushort* v = stackalloc ushort[] { 960, 768, 0, 0, 513, 514, 0, 0 };
        byte** planes = stackalloc byte*[] { (byte*)y, (byte*)u, (byte*)v };
        int* strides = stackalloc int[] { 10, 6, 8 };
        var frame = pack(width, height, planes, strides);
        y[0] = u[0] = v[0] = 0;
        _ = pack(width, height, planes, strides);
        ushort[] expected = [.. luma, 64, 960, 256, 768, 511, 513, 512, 514];
        var samples = MemoryMarshal.Cast<byte, ushort>(frame.Pixels.Span);
        if (frame.Width != 4 || frame.Height != 4 || frame.Format != VideoLayerFormat.P010HlgBt2020 ||
            frame.Pixels.Length != expected.Length * 2)
            throw new IOException($"Unexpected {provider.Name} HLG frame layout.");
        for (int i = 0; i < expected.Length; i++)
            if (samples[i] != expected[i] << 6)
                throw new IOException($"Unexpected {provider.Name} {width}x{height} P010 sample at {i}.");
    }

    static void CheckOutput(Type provider, int width, int height)
    {
        var playback = Activator.CreateInstance(Sink, [48000, 2, TimeProvider.System])!;
        var queue = Sink.GetMethod("QueueHlgVideo", Hidden)!.CreateDelegate<VideoDecoderOutput>(playback);
        var (pack, deliver) = Bind(provider, queue);
        var period = TimeSpan.FromMilliseconds(40);
        ushort* source = stackalloc ushort[32 * 18];
        byte** planes = stackalloc byte*[] { (byte*)source, (byte*)source, (byte*)source };
        int* strides = stackalloc int[] { 64, 32, 32 };
        int index = 0;
        void Push(int count)
        {
            for (int i = 0; i < count; i++)
            {
                new Span<ushort>(source, 32 * 18).Fill((ushort)++index);
                var picture = pack(width, height, planes, strides);
                // Include padded edges and both chroma planes in the overwrite check.
                if (MemoryMarshal.Cast<byte, ushort>(picture.Pixels.Span).IndexOfAnyExcept((ushort)(index << 6)) >= 0)
                    throw new IOException("Stale P010 sample after reuse.");
                deliver(picture, period * index, period);
            }
        }
        Push(32);
        long before = GC.GetAllocatedBytesForCurrentThread();
        Push(64);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        if (allocated > 64 * 512) throw new IOException($"{provider.Name} allocated {allocated} bytes for 64 P010 pictures.");

        foreach (string route in new[] { "public", "wrapper", "multicast" })
        {
            var retained = new List<ScreenFrame>();
            VideoDecoderOutput keep = (picture, _, _) => retained.Add(picture);
            (pack, deliver) = Bind(provider, route switch
            {
                "wrapper" => (picture, pts, duration) => { retained.Add(picture); queue(picture, pts, duration); },
                "multicast" => keep + queue,
                _ => keep
            });
            int first = index + 1;
            Push(32);
            if (retained.Count != 32 || retained.Select(f => f.Pixels).Distinct().Count() != 32 ||
                MemoryMarshal.Cast<byte, ushort>(retained[0].Pixels.Span)[0] != first << 6)
                throw new IOException($"{provider.Name} recycled a {route} picture.");
        }
        Console.WriteLine($"PASS {provider.Name} HLG playback allocated {allocated} bytes for 64 packed pictures after warmup.");
    }

    static void CheckValidation()
    {
        var playback = Activator.CreateInstance(Sink, [48000, 2, TimeProvider.System])!;
        var queue = Sink.GetMethod("QueueHlgVideo", Hidden)!.CreateDelegate<VideoDecoderOutput>(playback);
        var (_, transfer) = Bind(typeof(AomHlgDecoder), queue);
        var token = Sink.GetProperty("VideoCancellation", Hidden)!;
        using var pixels = new Unreadable();
        var valid = new ScreenFrame(pixels.Pixels, 2, 2) { Format = VideoLayerFormat.P010HlgBt2020 };
        var period = TimeSpan.FromMilliseconds(40);
        foreach (var output in new[] { queue, transfer })
        {
            foreach (var invalid in new[] { valid with { Format = VideoLayerFormat.Nv12Bt601 },
                valid with { Width = 1, Height = 4 }, valid with { Width = 0, Pixels = default },
                valid with { Width = 65536, Height = 65536 }, valid with { Pixels = pixels.Pixels[..11] } })
            {
                try { output(invalid, default, period); }
                catch (InvalidDataException) { continue; }
                throw new IOException("Invalid HLG metadata reached playback.");
            }
            token.SetValue(playback, new CancellationToken(true));
            output(valid with { Width = 1 }, default, period);
            token.SetValue(playback, CancellationToken.None);
            output(valid, default, period);
        }
    }

    // Model lazy GPU pixels. Metadata validation may only inspect Length.
    sealed class Unreadable : MemoryManager<byte>
    {
        internal ReadOnlyMemory<byte> Pixels => CreateMemory(12);
        public override Span<byte> GetSpan() => throw new IOException("Unexpected HLG readback.");
        public override MemoryHandle Pin(int elementIndex = 0) => throw new IOException("Unexpected HLG pin.");
        public override void Unpin() { }
        protected override void Dispose(bool disposing) { }
    }
}
