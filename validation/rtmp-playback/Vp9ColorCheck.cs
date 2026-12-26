using System.Reflection;
using HaishinKit.Codecs;
using HaishinKit.Mixer.Screens;
using HaishinKit.Streaming;

internal static class Vp9ColorCheck
{
    internal static void Run(bool legacy)
    {
        // Lossless 16x16 libvpx profile 0 keyframe, Y=64, U=V=192. Only the
        // color space and range nibble after the sync code varies between cases.
        byte[] key = Convert.FromBase64String("gkmDQiAA8AD2ADgkHBgAAAAgAAAQv///3FNgDH////3EPDh////3EPAAAA==");
        const VideoStreamCodec codec = VideoStreamCodec.Vp9;
        var registry = new VideoCodecRegistry();
        AudioCodecRegistry.Shared.Register(new VideoCancellationCheck.UnusedOpus());
        var failures = new List<string>();
        ScreenFrame? direct = null;
        using var decoder = VideoCodec.CreateDecoder(codec, (frame, _, _) => direct = frame, registry);
        foreach (var (color, y, u, v) in new[]
        {
            (0x00, 64, 192, 192), // Unspecified
            (0x20, 64, 192, 192), (0x30, 71, 185, 185), // BT.601 limited/full
            (0x40, 83, 184, 186), (0x50, 88, 178, 180)  // BT.709 limited/full
        })
        {
            key[4] = (byte)color;
            void Check(string route, ScreenFrame? frame)
            {
                if (frame is not { Width: 16, Height: 16, Pixels.Length: 384 } ||
                    frame.Pixels.Span[0] != (legacy ? 64 : y) ||
                    frame.Pixels.Span[256] != (legacy ? 192 : u) ||
                    frame.Pixels.Span[257] != (legacy ? 192 : v))
                    failures.Add($"{route} header {color:X2}");
            }
            direct = null;
            decoder.Push(key, TimeSpan.Zero);
            Check("direct", direct);
            if (color == 0x30) decoder.Reset();

            foreach (bool whep in new[] { true, false })
            {
                if (legacy && !whep) continue; // Enhanced RTMP already requires the color-aware bridge.
                const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Instance;
                var type = typeof(VideoCodec).Assembly.GetType("HaishinKit.Playback.DecodedMediaPlayback", true)!;
                var playback = Activator.CreateInstance(type, [48000, 2, TimeProvider.System])!;
                if (whep)
                {
                    using var stop = new CancellationTokenSource();
                    VideoCancellationCheck.DecodeWhep(playback, registry, stop, codec, key);
                }
                else
                {
                    using var receiver = VideoCancellationCheck.CreateRtmp(playback, registry, hlg: false);
                    var decode = receiver.GetType().GetMethod("Decode", hidden)!
                        .CreateDelegate<Action<byte, uint, Span<byte>>>(receiver);
                    decode(9, 0, [0x90, .. "vp09"u8, 0, 0, 0x82, 2, 2, 6, 0, 0]);
                    decode(9, 0, [0x91, .. "vp09"u8, .. key]);
                }
                var queue = type.GetField("video", hidden)!.GetValue(playback)!;
                var first = queue.GetType().GetProperty("First")!.GetValue(queue);
                Check(whep ? "WHEP" : "RTMP", (ScreenFrame?)first?.GetType().GetProperty("Value")!.GetValue(first));
            }
        }
        if (failures.Count != 0) throw new IOException($"Incorrect VP9 color: {string.Join(", ", failures)}.");
        if (legacy)
        {
            Console.WriteLine("PASS legacy VP9 direct and WHEP playback without color metadata.");
            return;
        }
        key[4] = 0xa0; // BT.2020 is outside this SDR decoder's supported matrices.
        try { decoder.Push(key, TimeSpan.Zero); throw new IOException("Accepted an unsupported VP9 matrix."); }
        catch (NotSupportedException) { }
        Console.WriteLine("PASS VP9 direct, WHEP and RTMP matrix/range conversion and unsupported matrix rejection.");
    }
}
