using System.Diagnostics;
using System.Runtime.InteropServices;
using HaishinKit.Mixer;
using HaishinKit.Mixer.Recording;
using HaishinKit.Mixer.Screens;
using HaishinKit.Streaming;
using NAudio.Wave;

namespace RtmpMonitor;

internal sealed record ProgramFormat(int Width, int Height, int FrameRate, int VideoBitrate, int AudioBitrate);
internal sealed record RecordingRequest(string Path, bool Audio)
{
    // The Linux sample uses Opus so that recording doesn't require an AAC encoder.
#if WINDOWS
    public static MediaRecordingContainer Container => MediaRecordingContainer.NativeMp4;
#else
    public static MediaRecordingContainer Container => OperatingSystem.IsMacOS()
        ? MediaRecordingContainer.NativeMp4 : MediaRecordingContainer.MpegTransportStream;
#endif

    public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public readonly TaskCompletionSource Finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public volatile bool Stop;
}

// Capture and compose once. Each network session owns a separate encoder, clock and audio cursor.
internal sealed class ProgramMixer(SceneViewModel scene, ProgramFormat format)
{
    private readonly object gate = new();
    private readonly List<AudioFeed> feeds = [];
    private readonly CancellationTokenSource shutdown = new();
    private Task worker = Task.CompletedTask;
    public ProgramFormat Format => format;
    public volatile ScreenFrame? Latest;
    public volatile bool Monochrome;
    public volatile int Peak;
    public volatile RecordingRequest? Recording;
    public readonly TaskCompletionSource Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task Completion => worker;

    public void Start() => worker = Task.Factory.StartNew(Render, CancellationToken.None,
        TaskCreationOptions.LongRunning, TaskScheduler.Default);

    public async Task StopAsync()
    {
        shutdown.Cancel();
        try { await worker; }
        finally { shutdown.Dispose(); }
    }

    public AudioFeed Subscribe()
    {
        var feed = new AudioFeed(this);
        lock (gate) feeds.Add(feed);
        return feed;
    }

    internal sealed class AudioFeed(ProgramMixer owner) : IWaveProvider, IDisposable
    {
        private readonly BufferedWaveProvider queue = new(new WaveFormat(48000, 16, 2))
            { BufferDuration = TimeSpan.FromMilliseconds(250), DiscardOnBufferOverflow = true };
        public WaveFormat WaveFormat => queue.WaveFormat;
        public void Add(byte[] bytes)
        {
            if (queue.BufferedDuration.TotalMilliseconds > 120) queue.ClearBuffer();
            queue.AddSamples(bytes, 0, bytes.Length);
        }
        public int Read(byte[] buffer, int offset, int count) => queue.Read(buffer, offset, count);
        public ScreenAudioFrame ReadFrame(int count)
        {
            var bytes = new byte[count * 4];
            Read(bytes, 0, bytes.Length);
            return new(MemoryMarshal.Cast<byte, short>(bytes).ToArray(), 2);
        }
        public void Dispose() { lock (owner.gate) owner.feeds.Remove(this); }
    }

    // A nanosecond clock multiplied by 48 kHz overflows Int64 after about 53 hours.
    internal static long Rescale(long value, long sourceRate, long targetRate) =>
        (long)((Int128)value * targetRate / sourceRate);

    private void Render()
    {
        var mixer = new MediaMixer(format.Width, format.Height);
        int fps = format.FrameRate;
        var test = new TestSignalScreenObject(fps, fps);
        var pcm = new short[2048];
        bool ts = RecordingRequest.Container == MediaRecordingContainer.MpegTransportStream;
        var silence = ts ? new short[pcm.Length] : null;
        var audioBytes = new byte[4096];
        var clock = Stopwatch.StartNew();
        long frame = 0, sample = 0;
        QueuedMediaRecording? writer = null;
        var token = shutdown.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                long video = Rescale(frame, fps, TimeSpan.TicksPerSecond);
                long audio = Rescale(sample, 48000, TimeSpan.TicksPerSecond);
                long next = Math.Min(video, audio);
                var delay = TimeSpan.FromTicks(next) - clock.Elapsed;
                if (delay > TimeSpan.Zero && token.WaitHandle.WaitOne(delay)) break;
                if (delay.TotalMilliseconds < -250 && writer == null)
                {
                    // Skip stale preview work after sleep or a slow file finalization.
                    long elapsed = clock.ElapsedTicks;
                    frame = Rescale(elapsed, Stopwatch.Frequency, fps);
                    sample = Rescale(elapsed, Stopwatch.Frequency, 48000);
                    continue;
                }
                var request = Recording;
                if (request != null && request.Stop)
                {
                    Finish(request, ref writer);
                    request = null;
                }
                if (video <= audio)
                {
                    var pixels = new byte[mixer.VideoFrameBytes];
                    mixer.MixVideo(scene.GetLayers(test.GetVideo(frame++), format.Width, format.Height), pixels);
                    if (Monochrome) pixels.AsSpan(format.Width * format.Height).Fill(128);
                    Latest = new(pixels, format.Width, format.Height);
                    Ready.TrySetResult();
                }
                else
                {
                    test.WriteAudio(sample, pcm);
                    scene.MixAudio(pcm);
                    sample += 1024;
                    int peak = 0;
                    foreach (var value in pcm) peak = Math.Max(peak, Math.Abs((int)value));
                    Peak = peak;
                    Buffer.BlockCopy(pcm, 0, audioBytes, 0, audioBytes.Length);
                    lock (gate) foreach (var feed in feeds) feed.Add(audioBytes);
                }

                if (request == null) continue;
                try
                {
                    if (writer == null)
                    {
                        if (video > audio) continue;
                        writer = new QueuedMediaRecording(format.Width, format.Height);
                        var encoding = new MediaMixerEncoding(fps, format.VideoBitrate, format.AudioBitrate,
                            ts ? AudioStreamCodec.Opus : AudioStreamCodec.AacRaw)
                        {
                            GopSize = ts ? (uint)fps * 2 : null
                        };
                        var tracks = ts || request.Audio ? MediaRecordingTracks.AudioVideo : MediaRecordingTracks.Video;
                        writer.Start(request.Path, encoding, RecordingRequest.Container, tracks);
                    }
                    if (!writer.AcceptingInput)
                    {
                        if (!writer.Running) Finish(request, ref writer);
                        continue;
                    }
                    // Start the shared recording timeline on the first video frame after initialization.
                    var time = TimeSpan.FromTicks(next);
                    if (video <= audio)
                    {
                        writer.Video(time, Latest!.Pixels.Span);
                        request.Started.TrySetResult();
                    }
                    else if (request.Started.Task.IsCompletedSuccessfully)
                    {
                        if (request.Audio) writer.Audio(time, pcm);
                        else if (silence != null) writer.Audio(time, silence);
                    }
                }
                catch (Exception error) { Finish(request, ref writer, error); }
            }
        }
        catch (Exception error)
        {
            Ready.TrySetException(error);
            throw;
        }
        finally
        {
            Ready.TrySetCanceled();
            if (Recording is { } request) Finish(request, ref writer);
        }
    }

    private void Finish(RecordingRequest request, ref QueuedMediaRecording? writer, Exception? error = null)
    {
        try
        {
            if (writer != null)
            {
                // This is the dedicated render thread. Drain accepted frames before announcing a saved file.
                writer.DisposeAsync().AsTask().GetAwaiter().GetResult();
                error ??= writer.LastError;
                // TS creates its file during startup. Only remove an empty file opened by this recorder.
                if (error == null && !request.Started.Task.IsCompleted && writer.TooShort &&
                    RecordingRequest.Container == MediaRecordingContainer.MpegTransportStream &&
                    writer.FilePath is { } opened && new FileInfo(opened) is { Exists: true, Length: 0 })
                    File.Delete(opened);
                if (error == null && request.Started.Task.IsCompletedSuccessfully &&
                    (writer.TooShort || writer.FilePath == null))
                    error = new IOException("Recording did not finalize.");
            }
        }
        catch (Exception closeError) { error ??= closeError; }
        writer = null;
        Recording = null;
        if (error == null && !request.Started.Task.IsCompleted) error = new OperationCanceledException();
        if (error == null)
        {
            try
            {
                if (new FileInfo(request.Path).Length == 0) error = new IOException("Empty recording.");
            }
            catch (Exception validationError) { error = validationError; }
        }
        if (error == null) request.Finished.TrySetResult();
        else
        {
            request.Started.TrySetCanceled();
            request.Finished.TrySetException(error);
        }
    }
}
