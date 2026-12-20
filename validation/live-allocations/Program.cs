using System.Diagnostics;
using System.Runtime;
using HaishinKit.Mixer;
using HaishinKit.Mixer.Audio;
using HaishinKit.Mixer.Video;
using HaishinKit.Streaming;

// Keep receiver allocations and GC independent of the sender. Require a decoded picture.
if (args is ["--receive"])
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
    await using var receiver = StreamSessionFactory.CreateRtmpListenerSession(0);
    await receiver.ConnectAsync(timeout.Token);
    Console.WriteLine((await receiver.WaitForLocalEndpointAsync(timeout.Token))!.Port);
    bool seen = false;
    for (long sample = 0; !timeout.IsCancellationRequested; sample += 960)
    {
        if (receiver.GetVideo() != null) seen = true;
        receiver.GetAudio(sample, 960);
        if (seen && receiver.PlaybackState == StreamPlaybackState.Listening) break;
        Thread.Sleep(20);
    }
    return seen ? 0 : 1;
}

long limit = long.MaxValue;
if (args.Length > 0 && (args is not ["--max-bytes-per-second", var value] ||
    !long.TryParse(value, out limit) || limit < 0))
    throw new ArgumentException("Expected [--max-bytes-per-second N].");

var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, RedirectStandardOutput = true };
if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
    start.ArgumentList.Add(typeof(Program).Assembly.Location);
start.ArgumentList.Add("--receive");
using var child = Process.Start(start)!;
try
{
    int port = int.Parse((await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15)))!);
    Publish(port, limit);
    if (!child.WaitForExit(10000) || child.ExitCode != 0)
        throw new IOException("Receiver did not finish with a decoded frame.");
    return 0;
}
finally
{
    if (!child.HasExited) child.Kill();
}

static void Publish(int port, long limit)
{
    const int width = 1280, height = 720, fps = 30, warmup = 5, duration = 30;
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
        long allocated = 0, producer = 0, mixVideo = 0, queueVideo = 0, mixAudio = 0, queueAudio = 0;
        int gen0 = 0, gen1 = 0, gen2 = 0, videoCount = 0, audioCount = 0, startSent = 0;
        TimeSpan pause = default;
        var timer = Stopwatch.StartNew();
        // A 150 Hz clock aligns 30 fps video with 20 ms audio blocks.
        for (int n = 0; n <= (warmup + duration) * 150; n++)
        {
            long target = (long)n * Stopwatch.Frequency / 150;
            while (timer.ElapsedTicks < target) Thread.Sleep(1);
            if (Volatile.Read(ref failure) is { } error) throw new IOException("Sender failed.", error);
            if (n == warmup * 150)
            {
                pause = GC.GetTotalPauseDuration();
                gen0 = GC.CollectionCount(0);
                gen1 = GC.CollectionCount(1);
                gen2 = GC.CollectionCount(2);
                startSent = Volatile.Read(ref sent);
                allocated = GC.GetTotalAllocatedBytes(true);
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
        allocated = GC.GetTotalAllocatedBytes(true) - allocated;
        gen0 = GC.CollectionCount(0) - gen0;
        gen1 = GC.CollectionCount(1) - gen1;
        gen2 = GC.CollectionCount(2) - gen2;
        pause = GC.GetTotalPauseDuration() - pause;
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
