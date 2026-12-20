using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using HaishinKit.Codecs;
using HaishinKit.Codecs.VideoToolbox;
using HaishinKit.Mixer;
using HaishinKit.Mixer.Audio;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Mixer.Video;
using HaishinKit.Streaming;

internal static class HlgEncoderValidation
{
    // Deliberately non-aligned to catch row stride and UV plane offset mistakes.
    const int width = 322, height = 180, size = width * height;

    static byte[] Pattern()
    {
        var p010 = new byte[size * 3];
        var words = MemoryMarshal.Cast<byte, ushort>(p010.AsSpan());
        words[..size].Fill(337 << 6);
        for (int i = size; i < words.Length; i += 2)
        {
            words[i] = 481 << 6;
            words[i + 1] = 683 << 6;
        }
        return p010;
    }

    internal static void Run(string destination)
    {
        const long duration = TimeSpan.TicksPerSecond / 30;
        var settings = new VideoEncoderSettings(width, height, 30, 900_000);
        var factory = new VideoToolboxHlgEncoderFactory();
        const VideoStreamCodec codec = VideoStreamCodec.HevcAnnexB;
        if (factory.IsAvailable(VideoStreamCodec.H264AnnexB, settings) ||
            VideoToolboxHlgEncoderFactory.CanEncode(settings with { Width = 321 }) ||
            !VideoToolboxHlgEncoderFactory.CanEncode(settings))
            throw new InvalidOperationException("Unexpected VideoToolbox HLG capabilities.");

        var registry = new VideoCodecRegistry();
        registry.RegisterEncoder(factory);
        using var encoder = registry.CreateEncoder(codec, settings);
        var p010 = Pattern();
        // HLG registration must not alter the default SDR encoder. Neither accepts the other layout.
        using (var sdr = new VideoCodecRegistry().CreateEncoder(codec, settings))
            RejectWrongLayout(sdr, p010);
        RejectWrongLayout(encoder, p010.AsSpan(0, size * 3 / 2));

        using var file = File.Create(destination);
        for (int i = 0; i < 24; i++)
        {
            if (i == 12)
            {
                encoder.RequestKeyFrame();
                if (encoder.SetTargetBitrate(1_000_000) != 1_000_000) throw new InvalidOperationException();
            }
            long pts = i * duration;
            var picture = encoder.Encode(p010, pts, duration).Single();
            if (picture.Timestamp != pts || picture.DecodeTimestamp != pts || picture.Data.Length == 0 ||
                (i is 0 or 12 && picture.IsKeyFrame != true))
                throw new InvalidDataException("Unexpected HEVC timing, payload or key frame.");
            file.Write(picture.Data);
        }
        if (encoder.Drain().Count != 0) throw new InvalidOperationException("Unexpected delayed HEVC packets.");
        Console.WriteLine("PASS VideoToolbox HEVC Main10 HLG: dedicated registry, layout, keyframes, bitrate, PTS and drain");
    }

    internal static async Task Loopback(VideoStreamCodec codec)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        int port;
        using (var socket = new TcpListener(IPAddress.Loopback, 0))
        {
            socket.Start();
            port = ((IPEndPoint)socket.LocalEndpoint).Port;
        }
        await using var receiver = new HaishinKit.Streaming.Rtmp.RtmpInput(hlgPlayback: true);
        if (codec == VideoStreamCodec.Av1)
        {
            if (!receiver.ProbeHlgAv1Decoder() || receiver.ProbeVulkanAv1Decoder())
                throw new IOException("Expected AV1 HLG decoding on macOS.");
            // Limited-range BT.2020 Main10 with PQ transfer (SVT-AV1, 96x64).
            using var decoder = new VideoToolboxAv1Decoder(
                (_, _, _) => throw new IOException("PQ was accepted as HLG."), hlg: true);
            try
            {
                decoder.Push(Convert.FromBase64String("EgAKDgIAAAUZb/4lfKhIgEggMhIQAJaBA44YYIAAAAMk/8aHpGA="), TimeSpan.Zero);
                throw new IOException("Expected rejection of PQ transfer.");
            }
            catch (NotSupportedException) { }
        }
        receiver.Listen(port);
        while (receiver.State == HaishinKit.Streaming.Rtmp.RtmpInputState.Connecting) await Task.Delay(10, token);
        if (receiver.State != HaishinKit.Streaming.Rtmp.RtmpInputState.Listening) throw new IOException("RTMP listener did not start.");

        using var hlg = new HlgVideoOutput(width, height, codec, VideoCompositorMode.Cpu);
        var mixer = new MediaMixer(width, height, null, new MixerAudioFormat(48000, 2));
        using var output = MediaMixerOutput.StartPublishing(mixer,
            format => HaishinKit.Streaming.StreamSessionFactory.CreatePublishingSession($"rtmp://127.0.0.1:{port}/live/hlg", format),
            new MediaMixerEncoding { VideoCodec = codec }, token, hlg.Registry);
        var p010 = hlg.Compose(
            [new(Pattern(), width, height, 0, 0, width, height) { Format = VideoLayerFormat.P010HlgBt2020 }]);
        var tone = new short[3200];
        for (int i = 0; i < tone.Length; i++) tone[i] = (short)(8000 * Math.Sin(2 * Math.PI * 440 * (i / 2) / 48000));
        var mixed = new short[tone.Length];
        bool sound = false;
        for (int i = 0; i < 90; i++)
        {
            var pts = TimeSpan.FromTicks(i * TimeSpan.TicksPerSecond / 30);
            ((IMediaMixerOutput)output).OnVideo(pts, p010, width, height);
            mixer.MixAudio([new AudioTrack(tone, 2)], mixed, pts);
            if (token.WaitHandle.WaitOne(33)) token.ThrowIfCancellationRequested();
            if (receiver.GetAudio(1600L * i, 1600) is { Channels: 2 } audio)
                sound |= audio.Samples.Span.ContainsAnyExcept((short)0);
            if (!sound || receiver.GetVideo() is not { } picture) continue;
            if (picture.Width != width || picture.Height != height || picture.Format != VideoLayerFormat.P010HlgBt2020)
                throw new InvalidDataException("Incorrect HLG loopback format.");
            var samples = MemoryMarshal.Cast<byte, ushort>(picture.Pixels.Span);
            if (samples.Length != size * 3 / 2 || ((samples[0] | samples[size] | samples[size + 1]) & 63) != 0)
                throw new InvalidDataException("Incorrect P010 packing.");
            if (Math.Abs((samples[0] >> 6) - 337) > 16 || Math.Abs((samples[size] >> 6) - 481) > 16 ||
                Math.Abs((samples[size + 1] >> 6) - 683) > 16)
                throw new InvalidDataException("Incorrect P010 components.");
            Console.WriteLine($"PASS HLG P010 composition, {codec} Main10 and Opus through MediaMixerOutput and Enhanced RTMP playback");
            return;
        }
        throw new IOException($"Missing HLG picture or audio from loopback ({receiver.State}).");
    }

    static void RejectWrongLayout(IVideoEncoder encoder, ReadOnlySpan<byte> frame)
    {
        try { encoder.Encode(frame, 0, 333333); }
        catch (ArgumentException) { return; }
        throw new InvalidOperationException("Accepted the wrong input pixel format.");
    }
}
