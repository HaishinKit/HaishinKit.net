using System.Net;
using System.Net.Sockets;
using HaishinKit.Codecs;
using HaishinKit.Streaming.Rtmp;
using HaishinKit.Streaming.Srt;
using HaishinKit.Streaming;

AdtsRecovery.Verify();
if (args is ["--adts-only"]) return;
foreach (bool srt in new[] { false, true })
{
    if (args is ["--without-fdk"])
    {
        await CheckMissingDecoder(srt);
        continue;
    }
    if (args is ["--hevc"])
    {
        await CheckPlayback(srt, 48_000, 2, VideoStreamCodec.HevcAnnexB);
        continue;
    }
    await CheckPlayback(srt, 48_000, 2);
    await CheckPlayback(srt, 44_100, 1);
}

static async Task CheckMissingDecoder(bool srt)
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
    var token = timeout.Token;
    var observer = new Observer(48_000, 2);
    await using IStreamPlayback input = srt
        ? new SrtListener { PlaybackObserver = observer }
        : new RtmpInput { PlaybackObserver = observer };
    using IStreamSession session = await Connect(input, token);
    await session.PublishAsync(new(new(VideoStreamCodec.H264AnnexB, 160, 96, 30, default),
        new(AudioStreamCodec.AacRaw, 48_000, 2, new byte[] { 0x11, 0x90 })), token);
    if (srt)
    {
        // Fill at least one TS message. The decoder must fail during configuration.
        for (int i = 0; i < 8; i++)
            await session.SendAudioAsync(new(new byte[256], TimeSpan.FromMilliseconds(21*i)), token);
    }
    await observer.Started.Task.WaitAsync(token);
    while (input is not (RtmpInput { State: RtmpInputState.Listening } or SrtListener { State: SrtInputState.Listening }))
        await Task.Delay(20, token);
    Console.WriteLine($"{(srt ? "SRT" : "RTMP")} listener recovered after missing AAC decoder.");
}

static async Task CheckPlayback(bool srt, int rate, int channels, VideoStreamCodec codec = VideoStreamCodec.H264AnnexB)
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    var token = timeout.Token;
    var observer = new Observer(rate, channels);
    await using IStreamPlayback input = srt
        ? new SrtListener { PlaybackObserver = observer }
        : new RtmpInput { PlaybackObserver = observer };
    using IStreamSession session = await Connect(input, token);
    try
    {
        Publish(session, input, observer, rate, channels, codec, token);
        Console.WriteLine($"{(srt ? "SRT" : "RTMP")} {codec} AAC-LC {rate} Hz, {channels} ch → 48 kHz stereo passed.");
    }
    finally { await session.CloseAsync(token); }
}

static async Task<IStreamSession> Connect(IStreamPlayback input, CancellationToken token)
{
    if (input is SrtListener listener)
    {
        listener.Start(IPAddress.Loopback, 0);
        while (listener.Endpoint is null)
        {
            if (listener.State == SrtInputState.Failed) throw new IOException("SRT bind failed.");
            await Task.Delay(10, token);
        }
        return new SrtStreamSession($"srt://127.0.0.1:{listener.Endpoint.Port}");
    }

    int port;
    using (var socket = new TcpListener(IPAddress.Loopback, 0))
    {
        socket.Start();
        port = ((IPEndPoint)socket.LocalEndpoint).Port;
    }
    ((RtmpInput)input).Listen(port);
    while (true)
    {
        try
        {
            using var probe = new TcpClient();
            await probe.ConnectAsync(IPAddress.Loopback, port, token);
            return new RtmpStreamSession($"rtmp://127.0.0.1:{port}/live/test");
        }
        catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionRefused)
        {
            await Task.Delay(20, token);
        }
    }
}

// Keep encoder instances on one processing thread.
static void Publish(IStreamSession session, IStreamPlayback input, Observer observer, int rate, int channels,
    VideoStreamCodec codec, CancellationToken token)
{
    // HEVC playback must also work on Linux hosts with no HEVC encoder.
    var hevc = codec == VideoStreamCodec.HevcAnnexB ? HevcSdrFixture.Pictures() : null;
    var format = hevc == null ? new VideoStreamFormat(codec, 160, 96, 30, default)
        : new VideoStreamFormat(codec, 320, 180, 25, default);
    int fps = format.FrameRate;
    int outputSamples = 48_000 / fps;
    using var video = hevc == null ? VideoCodec.CreateEncoder(codec, new(160, 96, fps, 500_000)) : null;
    using var audio = AudioCodec.CreateEncoder(AudioStreamCodec.AacRaw, new(rate, channels, 96_000));
    session.PublishAsync(new(format, audio.GetStreamFormat()), token)
        .GetAwaiter().GetResult();
    byte[] yuv = new byte[160 * 96 * 3 / 2];
    Array.Fill(yuv, (byte)128);
    short[] samples = new short[audio.SamplesPerFrame * channels];
    int sent = 0;
    bool audible = false;
    for (int i = 0; i < 100; i++)
    {
        long ticks = i * TimeSpan.TicksPerSecond / fps;
        IReadOnlyList<EncodedSample> frames = hevc == null
            ? video!.Encode(yuv, ticks, TimeSpan.TicksPerSecond / fps)
            : [new(hevc[i % hevc.Count], ticks) { IsKeyFrame = i % 8 == 0 }];
        foreach (var frame in frames)
            session.SendVideoAsync(new(frame.Data, TimeSpan.FromTicks(frame.Timestamp)) { IsKeyFrame = frame.IsKeyFrame == true }, token).GetAwaiter().GetResult();
        while (sent * fps <= i * rate)
        {
            for (int n = 0; n < samples.Length; n++)
                samples[n] = (short)(8000 * Math.Sin(2 * Math.PI * 440 * (sent + n / channels) / rate));
            session.SendAudioAsync(new(audio.Encode(samples), TimeSpan.FromSeconds((double)sent / rate)), token)
                .GetAwaiter().GetResult();
            sent += audio.SamplesPerFrame;
        }
        Thread.Sleep(1000 / fps);
        if (input.GetAudio((long)i * outputSamples, outputSamples) is { Channels: 2 } block)
            foreach (short value in block.Samples.Span) audible |= Math.Abs((int)value) > 100;
        if (audible && input.GetVideo() is not null && observer.Valid) return;
    }
    throw new InvalidDataException($"Playback failed: audible={audible}, observer={observer.Valid}.");
}

sealed class Observer(int rate, int channels) : IStreamPlaybackObserver
{
    private int packets;
    private long frames;
    private bool invalid;
    public volatile bool Valid;
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public void OnInputStreamStarted() => Started.TrySetResult();

    public void OnVideoFrame(TimeSpan pts) { }

    public void OnDecoderAudioBuffer(TimeSpan pts, ReadOnlySpan<short> samples, PlaybackPcmFormat format)
    {
        invalid |= format != new PlaybackPcmFormat(rate, channels) || samples.Length != 1024 * channels;
        packets++;
    }

    public void OnAudioBuffer(TimeSpan pts, ReadOnlySpan<short> samples, int sampleRate, int outputChannels)
    {
        invalid |= sampleRate != 48_000 || outputChannels != 2;
        frames += samples.Length / 2;
        invalid |= Math.Abs(frames - packets * 1024L * 48_000.0 / rate) >= 1;
        if (channels == 1)
            for (int i = 0; i < samples.Length; i += 2) invalid |= samples[i] != samples[i + 1];
        Valid = packets >= 20 && !invalid;
    }
}
