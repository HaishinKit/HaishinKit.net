using System.Net;
using System.Net.Sockets;
using HaishinKit.Codecs;
using HaishinKit.Mixer.Video;
using HaishinKit.Streaming;
using HaishinKit.Streaming.Rtmp;

internal static class HevcHlgLoopback
{
    public static async Task RunAsync(byte[] picture)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        int port;
        using (var socket = new TcpListener(IPAddress.Loopback, 0))
        {
            socket.Start();
            port = ((IPEndPoint)socket.LocalEndpoint).Port;
        }
        // x265 Main10 with bframes=3. The last pictures can be buffered when the next
        // SequenceStart switches to the zero-latency SPS without a SequenceEnd.
        byte[] buffered = Convert.FromBase64String(
            "AAAAAUABDAH//wIgAAADAJAAAAMAAAMAHpWUCQAAAAFCAQECIAAAAwCQAAADAAADAB6gMIEE2WVlSkwu" +
            "ahIkEggAAAMACAAAAwDwQAAAAAFEAcBxgRIAAAEoAawa4O/eM/7llf//3L75D8pJUC82CjyE6YPg");
        byte[][] reordered = [buffered, Convert.FromBase64String("AAAAAQIB0BleIDVA/tsEk4A="),
            Convert.FromBase64String("AAAAAQIB4ESXggNU/UUcdA=="), Convert.FromBase64String("AAAAAQAB4CT/6JAa4P1FHHQ=")];
        int[] order = [0, 3, 2, 1];
        var observer = new Observer();
        await using var input = new RtmpInput { HlgPlayback = true, PlaybackObserver = observer };
        if (!input.ProbeHlgHevcDecoder()) throw new IOException("HEVC HLG probe failed.");
        input.Listen(port);
        while (input.State == RtmpInputState.Connecting) await Task.Delay(10, token);
        using var session = new RtmpStreamSession($"rtmp://127.0.0.1:{port}/live/hlg");
        using var audio = AudioCodec.CreateEncoder(AudioStreamCodec.Opus, new(48000, 2, 96000));
        await session.PublishAsync(new(new(VideoStreamCodec.HevcAnnexB, 96, 64, 30, default), audio.GetStreamFormat()), token);
        short[] silence = new short[audio.SamplesPerFrame * 2];
        for (int i = 0, sent = 0; i < 90; i++)
        {
            var data = i < reordered.Length ? reordered[i] : picture;
            int pts = i < order.Length ? order[i] : i;
            await session.SendVideoAsync(new(data, TimeSpan.FromSeconds(pts / 30d), TimeSpan.FromSeconds(i / 30d))
                { IsKeyFrame = i == 0 || i >= reordered.Length }, token);
            while (sent <= i * 1600)
            {
                await session.SendAudioAsync(new(audio.Encode(silence), TimeSpan.FromSeconds(sent / 48000d)), token);
                sent += audio.SamplesPerFrame;
            }
            await Task.Delay(33, token);
            input.GetAudio(i * 1600L, 1600);
            if (observer.Times.Count < 5 || input.GetVideo() is not { } frame) continue;
            if (frame.Format != VideoLayerFormat.P010HlgBt2020 || frame.Width != 96 || frame.Height != 64)
                throw new InvalidDataException("Unexpected HEVC loopback frame.");
            if (!observer.Times.Take(5).SequenceEqual(new long[] { 0, 33, 66, 100, 133 }))
                throw new IOException($"Unexpected HEVC timestamps at configuration change: {string.Join(",", observer.Times)}");
            Console.WriteLine("HEVC HLG Enhanced RTMP loopback passed.");
            return;
        }
        throw new IOException($"No HEVC picture received ({input.State}).");
    }

    sealed class Observer : IStreamPlaybackObserver
    {
        public System.Collections.Concurrent.ConcurrentQueue<long> Times { get; } = new();
        public void OnVideoFrame(TimeSpan pts) => Times.Enqueue((long)pts.TotalMilliseconds);
        public void OnInputStreamStarted() { }
        public void OnDecoderAudioBuffer(TimeSpan pts, ReadOnlySpan<short> samples, PlaybackPcmFormat format) { }
        public void OnAudioBuffer(TimeSpan pts, ReadOnlySpan<short> samples, int sampleRate, int outputChannels) { }
    }
}
