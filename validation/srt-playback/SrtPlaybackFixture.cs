using System.Reflection;
using HaishinKit.Codecs;
using HaishinKit.Containers.MpegTs;
using HaishinKit.Streaming;
using HaishinKit.Streaming.Srt;

// Feed the real SRT receive path with multiplexed TS packets, without sockets or native codecs.
internal static class SrtPlaybackFixture
{
    internal const byte Track = 7;
    internal const int SelectedPid = 0x100 + 2 * Track;

    internal static int Pid(byte[] packet) => ((packet[1] & 31) << 8) | packet[2];

    internal static byte[] WithoutTimestamps(byte[] clip, params int[] indices)
    {
        var packets = clip.Chunk(188).ToArray();
        var starts = packets.Where(p => Pid(p) == SelectedPid && (p[1] & 0x40) != 0).ToArray();
        foreach (int index in indices)
        {
            var packet = starts[index];
            int pes = (packet[3] & 0x20) == 0 ? 4 : 5 + packet[4];
            packet[pes + 7] = 0;
            packet.AsSpan(pes + 9, packet[pes + 8]).Fill(0xff);
        }
        return [.. packets.SelectMany(p => p)];
    }

    internal static byte[] Switch(byte[] clip, byte sequence, bool movePid = false)
    {
        var packets = clip.Chunk(188).ToArray();
        foreach (var packet in packets)
        {
            if (Pid(packet) is 0 or 0x1000) packet[3] += sequence;
            if (movePid && Pid(packet) == SelectedPid) packet[2] += 2;
            if (movePid && Pid(packet) == 0x1000)
            {
                // Remap just the selected PID in the program map, retaining its HKMT track ID.
                int entry = packet.AsSpan().IndexOf(new byte[] { 0xe1, (byte)(SelectedPid & 255), 0xf0, 7 });
                if (entry < 0) throw new IOException("Missing selected video track in PMT.");
                packet[entry + 1] += 2;
            }
        }
        return [.. packets.SelectMany(p => p)];
    }

    internal static async Task<byte[]> Record(VideoStreamCodec codec, params (int Milliseconds, byte[] Data)[] samples)
    {
        string path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.ts");
        try
        {
            using var output = new TransportStreamRecording(path);
            var format = new VideoStreamFormat(codec, 160, 96, 25, default);
            await output.PublishAsync(new(format, new(AudioStreamCodec.AacRaw, 48000, 2, new byte[] { 0x11, 0x90 }))
                { AdditionalVideoTracks = [new(Track, format)] }, default);
            foreach (var (ms, data) in samples)
            {
                var pts = TimeSpan.FromMilliseconds(ms);
                await output.SendVideoAsync(new(data, pts), default);
                await output.SendVideoAsync(new(data, pts, pts - TimeSpan.FromMilliseconds(10)) { TrackId = Track }, default);
            }
            await output.CloseAsync(default);
            return File.ReadAllBytes(path);
        }
        finally { File.Delete(path); }
    }

    internal static async Task Play(IVideoDecoderFactory factory, byte[] packets, CancellationToken token = default)
    {
        var codecs = new VideoCodecRegistry();
        codecs.Register(factory);
        await using var listener = new SrtListener(codecs) { PlaybackObserver = factory as IStreamPlaybackObserver };
        var playback = typeof(SrtListener).GetField("playback", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(listener);
        var type = typeof(SrtListener).Assembly.GetType("HaishinKit.Streaming.Srt.SrtPlaybackDecoder", true)!;
        using var receiver = (IDisposable)Activator.CreateInstance(type, [playback, codecs, Track, (byte)0])!;
        if (token.CanBeCanceled)
            type.GetProperty("Cancellation", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(receiver, token);
        type.GetMethod("Push")!.CreateDelegate<Action<ReadOnlySpan<byte>>>(receiver)(packets);
        type.GetMethod("Finish")!.CreateDelegate<Action>(receiver)();
    }
}
