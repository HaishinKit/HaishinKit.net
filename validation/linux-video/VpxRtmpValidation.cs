using System.Net;
using System.Net.Sockets;
using HaishinKit.Codecs;
using HaishinKit.Streaming.Rtmp;
using HaishinKit.Streaming;

internal static class VpxRtmpValidation
{
    public static async Task Run()
    {
        var method = typeof(RtmpInput).GetMethod("GetPlaybackFourCc",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        foreach (bool hlg in new[] { false, true })
        {
            var codecs = (string[])method.Invoke(null, [null, hlg, false, new VideoCodecRegistry()])!;
            if (codecs.Contains("vp08") != !hlg || codecs.Contains("vp09") != !hlg)
                throw new InvalidOperationException("Expected VP8/VP9 only for SDR. Check libhkvpx.so.");
        }
        foreach (bool odd in new[] { false, true })
        {
            await Loopback(VideoStreamCodec.Vp8, odd);
            await Loopback(VideoStreamCodec.Vp9, odd);
        }
    }

    private static async Task Loopback(VideoStreamCodec codec, bool odd)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        int port;
        using (var socket = new TcpListener(IPAddress.Loopback, 0))
        {
            socket.Start();
            port = ((IPEndPoint)socket.LocalEndpoint).Port;
        }
        await using var input = new RtmpInput();
        input.Listen(port);
        while (input.State == RtmpInputState.Connecting) await Task.Delay(10, token);
        using var session = new RtmpStreamSession($"rtmp://127.0.0.1:{port}/live/test");
        StreamPublishFormat format;
        byte[] key, audioPacket;
        int audioFrames;
        using (var video = VideoCodec.CreateEncoder(codec, new(160, 96, 30, 400000)))
        using (var audio = AudioCodec.CreateEncoder(AudioStreamCodec.Opus, new(48000, 2, 96000)))
        {
            format = new(new(codec, 160, 96, 30, video.ReadSequenceHeader() ?? []), audio.GetStreamFormat());
            audioFrames = audio.SamplesPerFrame;
            audioPacket = audio.Encode(new short[audioFrames * 2]);
            var pixels = new byte[160 * 96 * 3 / 2];
            pixels.AsSpan(0, 160 * 96).Fill(64);
            pixels.AsSpan(160 * 96).Fill(192);
            // libvpx 159x95 I420 keyframes, Y=64, U=V=128. NV12 must extend both edges.
            key = odd ? Convert.FromBase64String(codec == VideoStreamCodec.Vp8
                ? "UAUAnQEqnwBfAABHCIWFiJmEiAICAAYoDwh1VJruIdVSa7iHVUmu4h1VJruIdVSa7iG8AP7+pTYA"
                : "gkmDQgAJ4AXmADgkHBhCAAAwYAAAZz///uFgE7uM+GT4AA==")
                : video.Encode(pixels, 0, 333333).Single().Data.ToArray();
        }
        await session.PublishAsync(format, token);
        if (!odd && codec == VideoStreamCodec.Vp9)
        {
            // Profile 0 has color_space and color_range just after the sync code.
            if (!key.AsSpan(1, 3).SequenceEqual(new byte[] { 0x49, 0x83, 0x42 }))
                throw new InvalidDataException("Expected VP9 keyframe.");
            key[4] = (byte)((key[4] & 0x0f) | 0x50); // BT.709, full range.
        }
        for (int i = 0, sent = 0; i < 90; i++)
        {
            await session.SendVideoAsync(new(key, TimeSpan.FromSeconds(i / 30d)) { IsKeyFrame = true }, token);
            while (sent <= i * 1600)
            {
                await session.SendAudioAsync(new(audioPacket, TimeSpan.FromSeconds(sent / 48000d)), token);
                sent += audioFrames;
            }
            await Task.Delay(33, token);
            input.GetAudio(i * 1600L, 1600);
            if (input.GetVideo() is not { } frame) continue;
            // Full-range BT.709 (64,192,192) becomes limited BT.601 (87,177,179).
            bool convert = !odd && codec == VideoStreamCodec.Vp9;
            int expected = convert ? 87 : 64;
            int u = odd ? 128 : convert ? 177 : 192;
            int v = odd ? 128 : convert ? 179 : 192;
            if (frame.Width != 160 || frame.Height != 96 || frame.Pixels.Length != 160 * 96 * 3 / 2 ||
                (odd && Math.Abs(frame.Pixels.Span[160 * 96 - 1] - expected) > 4) ||
                Math.Abs(frame.Pixels.Span[160 * 96] - u) > 4 ||
                Math.Abs(frame.Pixels.Span[160 * 96 + 1] - v) > 4 ||
                Math.Abs(frame.Pixels.Span[0] - expected) > 4)
                throw new InvalidDataException($"Unexpected {codec} image or range.");
            Console.WriteLine($"PASS Enhanced RTMP {codec} + Opus loopback (odd={odd}) and color range");
            return;
        }
        throw new IOException($"No {codec} frame received ({input.State}).");
    }
}
