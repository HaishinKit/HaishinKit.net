using System.Diagnostics;
using System.Runtime;
using HaishinKit.Codecs;
using HaishinKit.Mixer;
using HaishinKit.Mixer.Audio;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Mixer.Screens;
using HaishinKit.Mixer.Video;
using HaishinKit.Playback;
using HaishinKit.Streaming;

const int warmup = 5, duration = 30;
// Run each role in a separate process so collection counts belong to one side.
bool receive = args is ["--receive", ..];
if (receive) args = args[1..];
string mode = args is ["--buffered" or "--automatic" or "--preview" or "--gpu-preview" or "--screen" or "--retained-preview" or "--retained-screen", ..] ? args[0] : "--retained";
if (mode != "--retained") args = args[1..];
if (receive)
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
    bool gpuPreview = mode == "--gpu-preview";
    VideoCodecRegistry? codecs = null;
    DrainProbe? probe = null;
    if (gpuPreview)
    {
        const VideoStreamCodec codec = VideoStreamCodec.H264AnnexB;
        var factory = new GpuPlaybackDecoderFactory(codec) { PreviewOnly = true };
        if (!factory.IsAvailable(codec))
        {
            Console.Error.WriteLine("GPU preview unavailable for H.264 playback.");
            return 1;
        }
        codecs = new VideoCodecRegistry();
        probe = new DrainProbe(factory);
        codecs.Register(probe);
    }
    using var preview = mode is "--preview" or "--retained-preview" || gpuPreview ? new VideoPreviewOutput() : null;
    using var screen = mode is "--screen" or "--retained-screen" ? new MediaOutputScreenObject() : null;
    await using var receiver = StreamSessionFactory.CreateRtmpListenerSession(0, videoCodecs: codecs);
    var counter = new PlaybackCounter();
    receiver.PlaybackObserver = counter;
    var reader = mode == "--buffered" ? new PlaybackVideoReader() : null;
    var outputReader = mode is "--preview" or "--screen" ? new PlaybackVideoReader() : null;
    int drainCpu = 0;
    bool automatic = mode == "--automatic" || preview != null || screen != null;
    if (automatic)
    {
        // PreviewOnly permits the timestamp observer but no second video output.
        if (!gpuPreview) receiver.RegisterPlaybackOutput(counter);
        if (preview != null) receiver.RegisterPlaybackOutput(preview);
        if (screen != null) receiver.RegisterPlaybackOutput(screen);
        receiver.SetAutomaticPlayback(true, 48000, 960);
    }
    await receiver.ConnectAsync(timeout.Token);
    Console.WriteLine((await receiver.WaitForLocalEndpointAsync(timeout.Token))!.Port);
    var clock = new Stopwatch();
    ProcessCounters? start = null;
    TimeSpan measuredFrom = default;
    int pictures = 0, initialPictures = 0, initialDecoded = 0;
    int cpu = 0, gpu = 0;
    VideoSurfaceStorage storage = VideoSurfaceStorage.Cpu;
    GpuVideoStatistics? initialStats = null;
    ScreenFrame? previous = null;
    var pacing = Stopwatch.StartNew();
    for (long sample = 0; !timeout.IsCancellationRequested; sample += 960)
    {
        if (!automatic)
        {
            var frame = reader == null ? receiver.GetVideo() : reader.Read(receiver);
            receiver.GetAudio(sample, 960);
            if (frame != null && !ReferenceEquals(previous, frame)) pictures++;
            previous = frame;
        }
        else
        {
            if (!gpuPreview) pictures = counter.Calls;
            bool drained = false;
            if (preview != null && (probe != null
                ? probe.TryTake(preview, out var native, out var packed, out drained)
                : outputReader == null
                ? preview.TryTake(out native, out packed, out _)
                : preview.TryTake(outputReader, out native, out packed, out _)))
            {
                if (gpuPreview) pictures++;
                if (native != null) { storage = native.Storage; native.Dispose(); gpu++; }
                if (packed != null)
                {
                    if (drained) drainCpu++;
                    else cpu++;
                }
            }
            if (screen != null && (outputReader == null ? screen.GetFrame(sample / 960) : screen.ReadFrame(outputReader)) != null) cpu++;
        }
        if (pictures > 0 && !clock.IsRunning) clock.Start();
        if (start == null && clock.Elapsed.TotalSeconds >= warmup)
        {
            if (preview != null) initialStats = GpuVideoStatistics.Capture();
            start = ProcessCounters.Capture();
            measuredFrom = clock.Elapsed;
            initialPictures = pictures;
            initialDecoded = counter.Decoded;
            cpu = gpu = drainCpu = 0;
            storage = VideoSurfaceStorage.Cpu;
        }
        if (clock.IsRunning && receiver.PlaybackState == StreamPlaybackState.Listening) break;
        // Absolute deadlines keep the PCM clock from falling behind on every sleep.
        var delay = TimeSpan.FromMilliseconds((sample / 960 + 1) * 20) - pacing.Elapsed;
        if (delay > TimeSpan.Zero) Thread.Sleep(delay);
    }
    int decoded = counter.Decoded - initialDecoded;
    if (start == null || pictures <= initialPictures || decoded <= 0 || timeout.IsCancellationRequested ||
        ((preview != null || screen != null) && cpu + gpu == 0))
    {
        Console.Error.WriteLine($"Incomplete receiver measurement for {mode}: decodedV={decoded} pollsCPU={cpu} pollsGPU={gpu}.");
        return 1;
    }
    var (allocated, gen0, gen1, gen2, pause) = start.Value.Elapsed();
    double elapsed = (clock.Elapsed - measuredFrom).TotalSeconds;
    string count = gpuPreview ? "videoPolls" : automatic ? "videoCallbacks" : "observedV";
    string polls = preview != null || screen != null ? $"pollsCPU={cpu} pollsGPU={gpu} " : "";
    if (gpuPreview) polls += $"drainCPU={drainCpu} ";
    long failures = 0;
    if (initialStats != null)
    {
        var stats = GpuVideoStatistics.Capture();
        failures = stats.PlaybackReadbackFailures - initialStats.PlaybackReadbackFailures;
        polls += $"storage={storage} frameReadbacks={stats.FrameReadbacks - initialStats.FrameReadbacks} readbackFailures={failures} " +
            $"frameUploads={stats.FrameUploads - initialStats.FrameUploads} playbackReuploads={stats.PlaybackReuploads - initialStats.PlaybackReuploads} " +
            $"gpuCopies={stats.GpuCopies - initialStats.GpuCopies} ";
    }
    Console.WriteLine($"seconds={elapsed:F3} receiver={mode[2..]} decodedV={decoded} {count}={pictures - initialPictures} " +
        $"{polls}receiverAlloc={allocated} bytes/s={allocated / elapsed:F1} " +
        $"gen0={gen0} gen1={gen1} gen2={gen2} pauseTotalMs={pause.TotalMilliseconds:F4}");
    if (gpuPreview && (gpu == 0 || cpu != 0 || failures != 0))
    {
        Console.Error.WriteLine("GPU preview failed due to CPU fallback or failed readback.");
        return 1;
    }
    return 0;
}

long limit = long.MaxValue;
if (args.Length > 0 && (args is not ["--max-bytes-per-second", var value] ||
    !long.TryParse(value, out limit) || limit < 0))
    throw new ArgumentException("Expected [--buffered|--automatic|--preview|--gpu-preview|--screen|--retained-preview|--retained-screen] [--max-bytes-per-second N].");

var childInfo = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, RedirectStandardOutput = true };
if (Path.GetFileNameWithoutExtension(childInfo.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
    childInfo.ArgumentList.Add(typeof(Program).Assembly.Location);
childInfo.ArgumentList.Add("--receive");
if (mode != "--retained") childInfo.ArgumentList.Add(mode);
using var child = Process.Start(childInfo)!;
try
{
    var endpoint = await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15));
    if (endpoint == null) return 1;
    Publish(int.Parse(endpoint), limit);
    if (!child.WaitForExit(10000)) throw new TimeoutException("Receiver did not finish.");
    Console.Write(await child.StandardOutput.ReadToEndAsync());
    return child.ExitCode;
}
finally
{
    if (!child.HasExited) child.Kill();
}

static void Publish(int port, long limit)
{
    const int width = 1280, height = 720, fps = 30;
    var format = new MixerAudioFormat(48000, 2);
    var mixer = new MediaMixer(width, height, null, format);
    using var queue = new MediaSendQueue(width, height);
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    using var ready = new ManualResetEventSlim();
    Exception? failure = null;
    int sent = 0;
    var worker = new Thread(() =>
    {
        try
        {
            var outputMixer = new MediaMixer(width, height, null, format);
            using var output = MediaMixerOutput.StartPublishing(outputMixer, $"rtmp://127.0.0.1:{port}/live/probe",
                new MediaMixerEncoding(fps, 3000000, 128000, AudioStreamCodec.AacRaw), timeout.Token);
            ready.Set();
            queue.Send(output, output.TransportCompletion, format, timeout, TimeSpan.FromSeconds(10),
                _ => Interlocked.Increment(ref sent));
        }
        catch (Exception error)
        {
            Volatile.Write(ref failure, error);
            ready.Set();
        }
    }) { IsBackground = true };

    var canvas = new byte[width * height * 3 / 2];
    var image = new byte[canvas.Length];
    Array.Fill(image, (byte)128);
    var noise = new byte[width * height * 2];
    new Random(789).NextBytes(noise);
    VideoLayer[] layers = [new(image, width, height, 0, 0, width, height)];
    var audio = new short[1920];
    var mixed = new short[1920];
    AudioTrack[] tracks = [new(audio, 2)];
    for (int j = 0; j < 960; j++)
        audio[j * 2] = audio[j * 2 + 1] = (short)(5000 * Math.Sin(j * 2 * Math.PI * 400 / 48000));

    Console.WriteLine($"{Environment.Version} serverGC={GCSettings.IsServerGC} {GCSettings.LatencyMode} " +
        $"{width}x{height} {fps}fps H264 3000kbps AAC 128kbps");
    worker.Start();
    try
    {
        ready.Wait(timeout.Token);
        long producer = 0, mixVideo = 0, queueVideo = 0, mixAudio = 0, queueAudio = 0;
        int videoCount = 0, audioCount = 0, startSent = 0;
        ProcessCounters start = default;
        var timer = Stopwatch.StartNew();
        // A 150 Hz clock aligns 30 fps video with 20 ms audio blocks.
        for (int n = 0; n <= (warmup + duration) * 150; n++)
        {
            long target = (long)n * Stopwatch.Frequency / 150;
            while (timer.ElapsedTicks < target) Thread.Sleep(1);
            if (Volatile.Read(ref failure) is { } error) throw new IOException("Sender failed.", error);
            if (n == warmup * 150)
            {
                startSent = Volatile.Read(ref sent);
                start = ProcessCounters.Capture();
                producer = GC.GetAllocatedBytesForCurrentThread();
            }
            if (n == (warmup + duration) * 150) break;
            var pts = TimeSpan.FromTicks((long)n * TimeSpan.TicksPerSecond / 150);
            if (n % 5 == 0)
            {
                noise.AsSpan(n / 5 * 16 % (width * height), width * height).CopyTo(image);
                long before = GC.GetAllocatedBytesForCurrentThread();
                mixer.MixVideo(layers, canvas, pts);
                long after = GC.GetAllocatedBytesForCurrentThread();
                queue.Video(pts, canvas);
                if (n >= warmup * 150)
                {
                    videoCount++;
                    mixVideo += after - before;
                    queueVideo += GC.GetAllocatedBytesForCurrentThread() - after;
                }
            }
            if (n % 3 == 0)
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                mixer.MixAudio(tracks, mixed, pts, 48000);
                long after = GC.GetAllocatedBytesForCurrentThread();
                queue.Audio(pts, mixed);
                if (n >= warmup * 150)
                {
                    audioCount++;
                    mixAudio += after - before;
                    queueAudio += GC.GetAllocatedBytesForCurrentThread() - after;
                }
            }
        }
        producer = GC.GetAllocatedBytesForCurrentThread() - producer;
        var (allocated, gen0, gen1, gen2, pause) = start.Elapsed();
        double elapsed = timer.Elapsed.TotalSeconds - warmup;
        Console.WriteLine($"seconds={elapsed:F3} queuedV={videoCount} queuedA={audioCount} processedV={Volatile.Read(ref sent) - startSent} " +
            $"senderAlloc={allocated} bytes/s={allocated / elapsed:F1} producer={producer} " +
            $"mixVideo={mixVideo} queueVideo={queueVideo} mixAudio={mixAudio} queueAudio={queueAudio} " +
            $"gen0={gen0} gen1={gen1} gen2={gen2} pauseTotalMs={pause.TotalMilliseconds:F4}");
        queue.Drain();
        if (!worker.Join(15000)) throw new TimeoutException("Sender failed to drain.");
        if (failure != null) throw new IOException("Sender failed.", failure);
        if (sent != (warmup + duration) * fps) throw new IOException($"Incomplete queue drain ({sent} frames).");
        if (allocated / elapsed > limit) throw new InvalidOperationException("Sender allocation budget exceeded.");
    }
    finally
    {
        if (worker.IsAlive)
        {
            queue.Stop();
            timeout.Cancel();
            worker.Join(15000);
        }
    }
}

// This probe publishes a single sequence. Only after its actual decoder drain
// can teardown preserve unpresented pictures as CPU snapshots.
sealed class DrainProbe(IVideoDecoderFactory factory) : IVideoDecoderFactory
{
    public string Identifier => factory.Identifier;
    public IReadOnlyCollection<VideoStreamCodec> Codecs => factory.Codecs;
    public bool IsAvailable(VideoStreamCodec codec) => factory.IsAvailable(codec);
    private readonly object gate = new();
    private bool drained;

    internal bool TryTake(VideoPreviewOutput preview, out GpuVideoFrame? native, out ScreenFrame? packed,
        out bool afterDrain)
    {
        lock (gate)
        {
            afterDrain = drained;
            return preview.TryTake(out native, out packed, out _);
        }
    }

    private void SetDrained(bool value)
    {
        lock (gate) drained = value;
    }

    public IVideoDecoder Create(VideoStreamCodec codec, VideoDecoderOutput output) =>
        new Decoder(factory.Create(codec, output), this);

    sealed class Decoder(IVideoDecoder decoder, DrainProbe owner) : IVideoDecoder
    {
        public void Push(ReadOnlySpan<byte> data, TimeSpan presentationTime, TimeSpan? decodeTime = null)
        {
            owner.SetDrained(false);
            decoder.Push(data, presentationTime, decodeTime);
        }
        public void Drain()
        {
            decoder.Drain();
            owner.SetDrained(true);
        }
        public void Reset() => decoder.Reset();
        public void Dispose() => decoder.Dispose();
    }
}

sealed class PlaybackCounter : IStreamPlaybackOutput, IStreamPlaybackObserver
{
    private int calls, decoded;
    internal int Calls => Volatile.Read(ref calls);
    internal int Decoded => Volatile.Read(ref decoded);
    public void OnVideoFrame(TimeSpan presentationTime) => Interlocked.Increment(ref decoded);
    public void OnAudioBuffer(TimeSpan presentationTime, ReadOnlySpan<short> samples, int sampleRate, int channels) { }
    public void OnVideo(ScreenFrame frame) => Interlocked.Increment(ref calls);
    public void OnAudio(long firstSample, ScreenAudioFrame frame) { }
}

readonly record struct ProcessCounters(long Bytes, int Gen0, int Gen1, int Gen2, TimeSpan Pause)
{
    internal static ProcessCounters Capture() => new(GC.GetTotalAllocatedBytes(true),
        GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2), GC.GetTotalPauseDuration());

    internal ProcessCounters Elapsed()
    {
        var end = Capture();
        return new(end.Bytes - Bytes, end.Gen0 - Gen0, end.Gen1 - Gen1, end.Gen2 - Gen2, end.Pause - Pause);
    }
}
