using System.Runtime.InteropServices;
using HaishinKit.Codecs;
using HaishinKit.Mixer;
using HaishinKit.Mixer.Audio;
using HaishinKit.Streaming;
using static System.Buffers.Binary.BinaryPrimitives;

internal static class MixerLoopback
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate nint Interceptor(int peer, nint data, int size, nint context);

    // Capture decrypted packets before native SSRC-based routing. A RID offer
    // does not declare video SSRCs, so the test receiver demultiplexes by RID.
    [DllImport("datachannel", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcSetMediaInterceptorCallback(int peer, Interceptor callback);

    private const int Width = 320, Height = 192, Frames = 10;

    public static void Publish(Uri url, CancellationToken token)
    {
        var mixer = new MediaMixer(Width, Height, null, new MixerAudioFormat(48000, 2));
        var settings = new MediaMixerEncoding(25, 500_000, 96_000, AudioStreamCodec.Opus)
        {
            VideoRenditions = [new VideoRendition(7, 160_000)],
            GopSize = 25
        };
        using var output = MediaMixerOutput.StartPublishing(mixer, url.ToString(), settings, token);
        IMediaMixerOutput sink = output;
        byte[] pixels = new byte[Width * Height * 3 / 2];
        pixels.AsSpan(Width * Height).Fill(128);
        short[] pcm = new short[960 * 2];
        for (int i = 0; i < 960; ++i)
            pcm[2 * i] = pcm[2 * i + 1] = (short)(8000 * Math.Sin(i * 2 * Math.PI / 120));
        for (int i = 0; i < Frames; ++i)
        {
            pixels.AsSpan(0, Width * Height).Fill((byte)(64 + 10 * i));
            sink.OnVideo(TimeSpan.FromMilliseconds(i * 40), pixels, Width, Height);
            sink.OnAudio(TimeSpan.FromMilliseconds(i * 40), pcm, 48000);
            sink.OnAudio(TimeSpan.FromMilliseconds(i * 40 + 20), pcm, 48000);
            Thread.Sleep(40);
        }
    }

    public static void Verify(byte[][] packets)
    {
        var sources = new HashSet<uint>();
        var video = packets.Where(p => (p[1] & 0x7f) == 96).ToArray();
        var audio = packets.Where(p => (p[1] & 0x7f) == 111).ToArray();
        using var opus = AudioCodec.CreateDecoder(AudioStreamCodec.Opus);
        if (audio.Length < Frames * 2 || audio.Length > Frames * 2 + 1)
            throw new InvalidDataException($"Expected stereo Opus packets, got {audio.Length}.");
        sources.Add(ReadUInt32BigEndian(audio[0].AsSpan(8)));
        for (int i = 0; i < audio.Length; ++i)
        {
            var p = audio[i];
            if (p[0] != 0x80 || !sources.Contains(ReadUInt32BigEndian(p.AsSpan(8))) ||
                ReadUInt32BigEndian(p.AsSpan(4)) != 960 * i ||
                opus.Decode(p.AsSpan(12), out _, out _) is not { Length: 1920 } pcm || !pcm.Any(x => x > 1000))
                throw new InvalidDataException($"Incorrect Opus packet {i}.");
        }

        foreach (byte id in new byte[] { 0, 7 })
        {
            int scale = id == 0 ? 1 : 2;
            var layer = video.Where(p => p[23] == 'v' && p[24] == '0' + id).ToArray();
            if (layer.Length == 0) throw new InvalidDataException($"No packets for v{id}.");
            uint ssrc = ReadUInt32BigEndian(layer[0].AsSpan(8));
            if (!sources.Add(ssrc)) throw new InvalidDataException("Shared SSRC.");
            int decoded = 0;
            using var decoder = VideoCodec.CreateDecoder(VideoStreamCodec.H264AnnexB, (frame, _, _) =>
            {
                if (frame.Width != Width / scale || frame.Height != Height / scale ||
                    Math.Abs(frame.Pixels.Span[0] - (64 + 10 * decoded)) > 8)
                    throw new InvalidDataException($"Incorrect picture for v{id}.");
                decoded++;
            });
            using var accessUnit = new MemoryStream();
            int sent = 0;
            foreach (var p in layer)
            {
                if (p[0] != 0x90 || ReadUInt32BigEndian(p.AsSpan(8)) != ssrc ||
                    ReadUInt32BigEndian(p.AsSpan(4)) != sent * 3600)
                    throw new InvalidDataException($"Incorrect v{id} timestamp or SSRC.");
                var payload = p.AsSpan(16 + 4 * ReadUInt16BigEndian(p.AsSpan(14)));
                if ((payload[0] & 31) == 28)
                {
                    if ((payload[1] & 0x80) != 0)
                    {
                        accessUnit.Write([0, 0, 0, 1]);
                        accessUnit.WriteByte((byte)((payload[0] & 0xe0) | (payload[1] & 31)));
                    }
                    accessUnit.Write(payload[2..]);
                }
                else
                {
                    accessUnit.Write([0, 0, 0, 1]);
                    accessUnit.Write(payload);
                }
                if ((p[1] & 0x80) == 0) continue;
                decoder.Push(accessUnit.ToArray(), TimeSpan.FromMilliseconds(sent++ * 40));
                accessUnit.SetLength(0);
            }
            decoder.Drain();
            if (decoded != Frames || sent != Frames)
                throw new InvalidDataException($"v{id} expected {Frames} frames, received {sent}, decoded {decoded}.");
        }
        Console.WriteLine($"PASS WHIP MediaMixerOutput decoded {Frames} frames each at {Width}x{Height} and {Width / 2}x{Height / 2}, {audio.Length} Opus packets");
    }
}
