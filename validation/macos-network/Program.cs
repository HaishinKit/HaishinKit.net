using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using HaishinKit.Mixer;
using HaishinKit.Mixer.Audio;
using HaishinKit.Mixer.Screens;
using HaishinKit.Streaming;
using SrtInput = HaishinKit.Streaming.Srt.SrtListener;
using WhepInput = HaishinKit.Streaming.WebRtc.WhepPlayback;

if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();
if (args.Length != 4 || !int.TryParse(args[2], out int seconds) || seconds is < 5 or > 60)
    throw new ArgumentException("publish|receive-srt|receive-whep URL SECONDS OUTPUT_DIRECTORY");
string mode = args[0], url = args[1], directory = Path.GetFullPath(args[3]);
var endpoint = new Uri(url);
if (endpoint.Host != "localhost" && (!System.Net.IPAddress.TryParse(endpoint.Host, out var address) || !System.Net.IPAddress.IsLoopback(address)))
    throw new ArgumentException("This validation harness only accepts localhost endpoints.");
Directory.CreateDirectory(directory);
using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(90));
if (mode == "publish") { Publish(url, seconds); return; }
int audioBlock = int.TryParse(Environment.GetEnvironmentVariable("HK_AUDIO_BLOCK"), out int configuredBlock) ? configuredBlock : 960;
if (audioBlock is not (960 or 1024)) throw new ArgumentException("HK_AUDIO_BLOCK must be 960 or 1024.");
var observation = new Observation(directory) { AudioBlockFrames = audioBlock };
IStreamPlayback playback;
IAsyncDisposable lifetime;
if (mode == "receive-srt")
{
    var input = new SrtInput { PlaybackObserver = observation };
    input.Play(url);
    playback = input; lifetime = input;
}
else if (mode == "receive-whep")
{
    var input = await WhepInput.ConnectObservedAsync(new Uri(url), VideoStreamCodec.H264AnnexB,
        observation, cancellation: cancellation.Token);
    playback = input; lifetime = input;
}
else throw new ArgumentException("Unknown mode.");
Console.WriteLine("RECEIVE_STARTED");
await using (lifetime)
{
    var timer = Stopwatch.StartNew();
    TimeSpan? mediaStart = null;
    long tick = 0;
    ScreenFrame? previous = null;
    while (timer.Elapsed < TimeSpan.FromSeconds(seconds + 15))
    {
        cancellation.Token.ThrowIfCancellationRequested();
        if (playback.GetVideo() is { } frame && !ReferenceEquals(frame, previous))
        {
            observation.Render(frame); previous = frame;
            mediaStart ??= timer.Elapsed;
        }
        long due = timer.ElapsedMilliseconds * 48000 / (1000 * audioBlock);
        while (tick < due)
            if (playback.GetAudio(tick++ * audioBlock, audioBlock) is { } pcm) observation.PullAudio(pcm);
        if (mediaStart is { } start && timer.Elapsed - start >= TimeSpan.FromSeconds(seconds)) break;
        await Task.Delay(10, cancellation.Token);
    }
    observation.ElapsedSeconds = timer.Elapsed.TotalSeconds;
}
observation.Finish(seconds);

void Publish(string destination, int duration)
{
    bool rtc = destination.StartsWith("http", StringComparison.OrdinalIgnoreCase);
    var mixer = new MediaMixer(1280, 720, null, new MixerAudioFormat(48000, 2));
    var settings = new MediaMixerEncoding(30, 3_000_000, 128_000, rtc ? AudioStreamCodec.Opus : AudioStreamCodec.AacRaw)
    {
        GopSize = 60,
        AdaptVideoBitrate = true
    };
    using var output = MediaMixerOutput.StartPublishing(mixer, destination, settings, cancellation.Token);
    var signal = new TestSignalScreenObject();
    IMediaMixerOutput sink = output;
    int block = rtc ? 960 : 1024;
    var pcm = new short[block * 2];
    var clock = Stopwatch.StartNew();
    long video = 0, audio = 0;
    Console.WriteLine("PUBLISH_STARTED");
    while (clock.Elapsed < TimeSpan.FromSeconds(duration))
    {
        cancellation.Token.ThrowIfCancellationRequested();
        long vt = video * TimeSpan.TicksPerSecond / 30, at = audio * TimeSpan.TicksPerSecond / 48000;
        var when = TimeSpan.FromTicks(Math.Min(vt, at));
        var delay = when - clock.Elapsed;
        if (delay > TimeSpan.Zero && cancellation.Token.WaitHandle.WaitOne(delay)) cancellation.Token.ThrowIfCancellationRequested();
        if (vt <= at)
        {
            sink.OnVideo(TimeSpan.FromTicks(vt), signal.GetVideo(video++).Pixels.Span, 1280, 720);
        }
        else
        {
            signal.WriteAudio(audio, pcm);
            sink.OnAudio(TimeSpan.FromTicks(at), pcm, 48000); audio += block;
        }
        if (output.TransportCompletion.IsCompleted) output.TransportCompletion.GetAwaiter().GetResult();
    }
    File.WriteAllText(Path.Combine(directory, "publish.json"), JsonSerializer.Serialize(new
    {
        Source = "C# TestSignal", Width = 1280, Height = 720, FrameRate = 30, Video = "H.264 Baseline / no B frames",
        Audio = rtc ? "Opus" : "AAC-LC", SampleRate = 48000, Channels = 2, LeftHz = 440, RightHz = 880,
        VideoFrames = video, AudioSamplesPerChannel = audio, ElapsedSeconds = clock.Elapsed.TotalSeconds
    }, new JsonSerializerOptions { WriteIndented = true }));
    Console.WriteLine($"PUBLISH_FINISHED video={video} audio_samples={audio}");
}

sealed class Observation(string directory) : IStreamPlaybackObserver
{
    private readonly object gate = new();
    private readonly FileStream pcm = File.Create(Path.Combine(directory, "decoded.s16le"));
    private readonly List<long> videoPts = [];
    private readonly HashSet<string> images = [];
    private long samples;
    private double squares;
    private int width, height;
    public double ElapsedSeconds;
    public int AudioBlockFrames;
    private long renderedAudioFrames;
    public void PullAudio(ScreenAudioFrame frame)
    {
        if (frame.Channels != 2 || frame.Samples.Length != AudioBlockFrames * 2) throw new InvalidDataException("Incorrect playback block size.");
        renderedAudioFrames += frame.Samples.Length / 2;
    }
    public void OnVideoFrame(TimeSpan presentationTime) { lock (gate) videoPts.Add(presentationTime.Ticks); }
    public void OnAudioBuffer(TimeSpan presentationTime, ReadOnlySpan<short> data, int sampleRate, int channels)
    {
        if (sampleRate != 48000 || channels != 2) throw new InvalidDataException("Expected 48k stereo playback PCM.");
        lock (gate)
        {
            pcm.Write(MemoryMarshal.AsBytes(data));
            samples += data.Length;
            foreach (short value in data) squares += (double)value * value;
        }
    }
    public void Render(ScreenFrame frame)
    {
        lock (gate) { width = frame.Width; height = frame.Height; images.Add(Convert.ToHexString(SHA256.HashData(frame.Pixels.Span))); }
    }
    public void Finish(int requestedSeconds)
    {
        lock (gate)
        {
            pcm.Dispose();
            double decodedSeconds = samples / 96000d, rms = samples == 0 ? 0 : Math.Sqrt(squares / samples);
            double videoSeconds = videoPts.Count < 2 ? 0 : (videoPts.Max() - videoPts.Min()) / 1e7;
            File.WriteAllText(Path.Combine(directory, "receive.json"), JsonSerializer.Serialize(new
            {
                RequestedSeconds = requestedSeconds, ElapsedSeconds, Width = width, Height = height,
                DecoderVideoFrames = videoPts.Count, DistinctPresentedFrames = images.Count,
                VideoPtsSeconds = videoSeconds, DecodedAudioSeconds = decodedSeconds, RmsPcm16 = rms,
                SampleRate = 48000, Channels = 2, AudioBlockFrames, PlaybackAudioSeconds = renderedAudioFrames / 48000d
            }, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"RECEIVE_FINISHED frames={videoPts.Count} distinct={images.Count} audio_seconds={decodedSeconds:F3} rms={rms:F1}");
            if (width != 1280 || height != 720 || images.Count < 10 || videoSeconds < requestedSeconds - 1 ||
                decodedSeconds < requestedSeconds - 1 || renderedAudioFrames / 48000d < requestedSeconds - 2 || rms < 200)
                throw new InvalidDataException("Insufficient decoded video/audio observation.");
        }
    }
}
