using System.Net;
using System.Net.Sockets;
using HaishinKit.Mixer.Audio;
using HaishinKit.Mixer.Video;
using HaishinKit.Codecs;
using HaishinKit.Mixer;
using HaishinKit.Streaming.Rtmp;
using HaishinKit.Streaming;

internal static class Program
{
    [MTAThread]
    private static void Main()
    {
        RunLoopback();
        var video = new TrackingVideoFactory();
        var audio = new TrackingAudioFactory();
        VideoCodecRegistry.Shared.RegisterEncoder(video);
        AudioCodecRegistry.Shared.RegisterEncoder(audio);
        RunLoopback();
        if (video.Created != 1 || audio.Created != 1)
            throw new InvalidOperationException("RTMP must select each registered encoder exactly once.");
        VerifyInvalidEncoderIsDisposed(audio);
        VerifyDisposedVideoEncoderRejectsCalls();
        Console.WriteLine("Default and registered RTMP H.264/Opus encoders and invalid encoder cleanup passed.");
    }

    private static void RunLoopback()
    {
        const int width = 160, height = 96, sampleRate = 48_000;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        int port;
        using (var reservation = new TcpListener(IPAddress.Loopback, 0))
        {
            reservation.Start();
            port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        }

        var input = new RtmpInput();
        try
        {
            input.Listen(port);
            WaitForListener(port, timeout.Token);
            var mixer = new MediaMixer(width, height, compositor: null, new MixerAudioFormat(sampleRate, 2));
            using var publisher = MediaMixerOutput.StartPublishing(mixer, $"rtmp://127.0.0.1:{port}/live/test",
                new MediaMixerEncoding(AudioCodec: AudioStreamCodec.Opus), timeout.Token);
            byte[] picture = new byte[mixer.VideoFrameBytes];
            byte[] destination = new byte[picture.Length];
            Array.Fill(picture, (byte)128);
            for (int row = 0; row < height; row++)
                picture.AsSpan(row * width, width / 2).Fill(64);
            VideoLayer[] layers = [new(picture, width, height, 0, 0, width, height)];
            short[] pcm = new short[2048];
            short[] mixed = new short[pcm.Length];
            AudioTrack[] tracks = [new(pcm, 2)];
            long audioPosition = 0;
            bool pictureSeen = false, audioSeen = false;
            for (int frame = 0; frame < 90 && !(pictureSeen && audioSeen); frame++)
            {
                var pts = TimeSpan.FromTicks(frame * TimeSpan.TicksPerSecond / 30);
                mixer.MixVideo(layers, destination, pts);
                while (audioPosition * 30 <= frame * (long)sampleRate)
                {
                    for (int sample = 0; sample < pcm.Length / 2; sample++)
                        pcm[sample * 2] = pcm[sample * 2 + 1] =
                            (short)(8000 * Math.Sin(2 * Math.PI * 440 * (audioPosition + sample) / sampleRate));
                    mixer.MixAudio(tracks, mixed, TimeSpan.FromTicks(audioPosition * TimeSpan.TicksPerSecond / sampleRate), sampleRate);
                    audioPosition += pcm.Length / 2;
                }
                Thread.Sleep(25);
                if (input.GetVideo() is { Width: width, Height: height } video)
                    pictureSeen |= video.Pixels.Span[width / 4] != video.Pixels.Span[3 * width / 4];
                if (input.GetAudio(frame * 1600L, 1600) is { Channels: 2 } audio)
                {
                    foreach (var sample in audio.Samples.Span)
                        audioSeen |= sample != 0;
                }
            }

            if (!pictureSeen || !audioSeen)
                throw new InvalidOperationException($"RTMP output failed: {input.State}, video={pictureSeen}, audio={audioSeen}.");
        }
        finally
        {
            input.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static void WaitForListener(int port, CancellationToken cancellation)
    {
        while (true)
        {
            try
            {
                using var probe = new TcpClient();
                probe.ConnectAsync(IPAddress.Loopback, port, cancellation).AsTask().GetAwaiter().GetResult();
                return;
            }
            catch (SocketException error) when (error.SocketErrorCode == SocketError.ConnectionRefused)
            {
                cancellation.ThrowIfCancellationRequested();
                Thread.Sleep(30);
            }
        }
    }

    private static void VerifyDisposedVideoEncoderRejectsCalls()
    {
        var encoder = new VideoCodecRegistry().CreateEncoder(VideoStreamCodec.H264AnnexB, new(160, 96, 30, 640_000));
        encoder.Dispose();
        encoder.Dispose();
        try
        {
            encoder.Drain();
            throw new InvalidOperationException("A disposed encoder accepted Drain.");
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static void VerifyInvalidEncoderIsDisposed(TrackingAudioFactory factory)
    {
        var invalid = new InvalidOpusEncoder();
        factory.Override = invalid;
        try
        {
            using var output = MediaMixerOutput.StartPublishing(new MediaMixer(160, 96),
                "rtmp://127.0.0.1:1935/live/test", new MediaMixerEncoding(AudioCodec: AudioStreamCodec.Opus));
            throw new InvalidOperationException("The RTMP publisher accepted an invalid Opus encoder.");
        }
        catch (NotSupportedException) when (invalid.DisposeCount == 1)
        {
        }
    }

    private sealed class InvalidOpusEncoder : IAudioEncoder
    {
        public int DisposeCount { get; private set; }
        public int SamplesPerFrame => 1024;
        public int Lookahead => 0;
        public AudioStreamFormat GetStreamFormat() => throw new InvalidOperationException();
        public byte[] Encode(ReadOnlySpan<short> pcm) => throw new InvalidOperationException();
        public void Dispose() => DisposeCount++;
    }

    private sealed class TrackingVideoFactory : IVideoEncoderFactory
    {
        public int Created { get; private set; }
        public string Identifier => "rtmp-validation";
        public IReadOnlyCollection<VideoStreamCodec> Codecs => [VideoStreamCodec.H264AnnexB];
        public bool IsAvailable(VideoStreamCodec codec, VideoEncoderSettings settings) => true;

        public IVideoEncoder Create(VideoStreamCodec codec, VideoEncoderSettings settings)
        {
            var encoder = new VideoCodecRegistry().CreateEncoder(codec, settings);
            Created++;
            return encoder;
        }
    }

    private sealed class TrackingAudioFactory : IAudioEncoderFactory
    {
        public IAudioEncoder? Override { get; set; }
        public int Created { get; private set; }
        public string Identifier => "rtmp-validation";
        public IReadOnlyCollection<AudioStreamCodec> Codecs => [AudioStreamCodec.Opus];
        public bool IsAvailable(AudioStreamCodec codec, AudioEncoderSettings settings) => true;

        public IAudioEncoder Create(AudioStreamCodec codec, AudioEncoderSettings settings)
        {
            var encoder = Override ?? new AudioCodecRegistry().CreateEncoder(codec, settings, "libopus");
            Created++;
            return encoder;
        }
    }
}
