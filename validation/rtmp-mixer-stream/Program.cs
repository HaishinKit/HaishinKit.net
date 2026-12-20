using System.Net.Sockets;
using HaishinKit.Mixer;
using HaishinKit.Mixer.Audio;
using HaishinKit.Mixer.Video;
using HaishinKit.Mixer.Screens;
using HaishinKit.Streaming;
using HaishinKit.Streaming.Rtmp;

var codec = args.Length == 0 ? VideoStreamCodec.H264AnnexB : Enum.Parse<VideoStreamCodec>(args[0], true);
var audioCodec = args.Length < 2 ? AudioStreamCodec.Opus : Enum.Parse<AudioStreamCodec>(args[1], true);
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
await LoopbackAsync(disconnect: false, timeout.Token);
await LoopbackAsync(false, timeout.Token, independent: true);
await LoopbackAsync(disconnect: true, timeout.Token);

async Task LoopbackAsync(bool disconnect, CancellationToken token, bool independent = false)
{
    const int width = 160, height = 96, sampleRate = 48_000, samplesPerFrame = sampleRate / 30;
    await using var listener = StreamSessionFactory.CreateRtmpListenerSession(0, independent ? new StreamTrackSelection(3, 4) : default(StreamTrackSelection));
    await listener.ConnectAsync(token);
    await using var connection = new RtmpConnection();
    await connection.ConnectAsync(new Uri($"rtmp://127.0.0.1:{listener.LocalEndpoint!.Port}/live"), token);
    if (!connection.ServerCapabilities.SupportsNanosecondTimestamps ||
        !connection.ServerCapabilities.SupportsVideoMetadata)
        throw new InvalidDataException("The SDK listener did not advertise its Enhanced RTMP capabilities.");
    await using var stream = new RtmpStream(connection)
    {
        VideoSettings = new VideoCodecSettings { Codec = codec, Bitrate = 400_000 },
        AudioSettings = new AudioCodecSettings { Codec = audioCodec, Bitrate = 96_000 }
    };
    try
    {
        await stream.PublishAsync("missing-mixer", token);
        throw new InvalidDataException("The stream accepted a publication without a source.");
    }
    catch (InvalidOperationException) { }

    var mixer = new MediaMixer(width, height, null, new MixerAudioFormat(sampleRate, 2));
    if (independent)
    {
        stream.VideoSettings = stream.VideoSettings with { VideoInputs = [new(3, width, height, 300_000)] };
        stream.AudioSettings = stream.AudioSettings with { AudioMixTracks = [new(4, 96_000)] };
        mixer.SetAudioBus(4, 0);
    }
    mixer.AddOutput(stream);
    var settings = stream.VideoSettings;
    try
    {
        stream.VideoSettings = settings with { Bitrate = 0 };
        await stream.PublishAsync("invalid-settings", token);
        throw new InvalidDataException("The encoder accepted a zero bitrate.");
    }
    catch (ArgumentOutOfRangeException) { }
    stream.VideoSettings = settings;
    using var startup = CancellationTokenSource.CreateLinkedTokenSource(token);
    await stream.PublishAsync("camera", startup.Token);
    if (stream.SelectedVideoCodec != codec || stream.SelectedAudioCodec != audioCodec)
        throw new InvalidDataException("Explicit codec selection changed.");
    await startup.CancelAsync(); // The startup token must not end a running publication.
    try
    {
        mixer.RemoveOutput(stream);
        throw new InvalidDataException("The active mixer publication lost its source.");
    }
    catch (InvalidOperationException) { }
    var completion = stream.Completion;
    if (disconnect)
    {
        await listener.CloseAsync(token);
        try
        {
            await completion.WaitAsync(TimeSpan.FromSeconds(5), token);
            throw new InvalidDataException("The encoder did not report the idle peer disconnect.");
        }
        catch (Exception error) when (error is IOException or SocketException) { }
        Console.WriteLine("PASS: server disconnect reached the idle mixer publication.");
        return;
    }

    byte[] picture = new byte[mixer.VideoFrameBytes], destination = new byte[mixer.VideoFrameBytes];
    Array.Fill(picture, (byte)128);
    for (int row = 0; row < height; row++) picture.AsSpan(row * width, width / 2).Fill(64);
    VideoLayer[] layers = [new(picture, width, height, 0, 0, width, height)];
    if (independent)
    {
        var isolated = new ScreenFrame(picture, width, height);
        mixer.VideoOutputTracks.AttachObject(3, new ScreenObject(Guid.NewGuid(), "Camera",
            new(0, 0, width, height), _ => isolated));
        layers = []; // The program stays black.
    }
    short[] tone = new short[samplesPerFrame * 2], mixed = new short[tone.Length];
    for (int i = 0; i < samplesPerFrame; i++)
        tone[2 * i] = tone[2 * i + 1] = (short)(8000 * Math.Sin(2 * Math.PI * 480 * i / sampleRate));
    // Cancel the tone in the program only. A receiver selecting track zero would hear silence.
    AudioTrack[] tracks = independent ? [new(tone, 2), new(tone.Select(v => (short)-v).ToArray(), 2)] : [new(tone, 2)];
    bool videoSeen = false, audioSeen = false;
    int frame = 0;
    for (; frame < 120 && !(videoSeen && audioSeen); frame++)
    {
        if (completion.IsCompleted) await completion;
        var pts = TimeSpan.FromTicks(frame * TimeSpan.TicksPerSecond / 30);
        mixer.MixVideo(layers, destination, pts);
        mixer.MixAudio(tracks, mixed, pts);
        // The caller may immediately reuse both borrowed output buffers.
        Array.Clear(destination);
        Array.Clear(mixed);
        await Task.Delay(33, token);
        if (listener.GetAudio(frame * samplesPerFrame, samplesPerFrame) is { Channels: 2 } block)
            audioSeen |= block.Samples.Span.ContainsAnyExcept((short)0);
        if (listener.GetVideo() is { Width: width, Height: height } image)
            videoSeen |= image.Pixels.Span[3 * width / 4] - image.Pixels.Span[width / 4] > 30;
    }
    if (!videoSeen || !audioSeen)
        throw new InvalidDataException($"Missing decoded media (video={videoSeen}, audio={audioSeen}).");
    // Stop without waiting for the last 100 ms of PCM to leave the queue.
    long sent = stream.GetStatistics().Total.AudioUnits;
    for (int i = 0; i < 3; i++)
        mixer.MixAudio(tracks, mixed, TimeSpan.FromTicks((frame + i) * TimeSpan.TicksPerSecond / 30));
    await stream.CloseAsync().WaitAsync(token);
    await completion.WaitAsync(token);
    if (stream.GetStatistics().Total.AudioUnits < sent + 3)
        throw new InvalidDataException("Closing discarded queued audio.");
    mixer.RemoveOutput(stream);
    Console.WriteLine($"PASS: {codec} and non-silent {audioCodec} via mixer, RTMP stream and local listener (independent={independent}).");
}
