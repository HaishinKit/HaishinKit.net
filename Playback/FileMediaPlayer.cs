using System.Diagnostics;
using HaishinKit.Codecs;
using HaishinKit.Mixer.Screens;
using HaishinKit.Containers.MpegTs;
using HaishinKit.Streaming;

namespace HaishinKit.Playback;

// The decoder and its state belong to one MTA worker. The UI only observes
// the latest immutable frame, so pausing or closing a layer never blocks it.
/// <summary>Demuxes, decodes and schedules bounded local video files for mixer layers.</summary>
/// <remarks>Poll Latest for immutable frames; mix Audio only while unpaused. Pause stops the
/// presentation clock. Dispose cancels the worker, and DisposeAsync waits for decoder teardown.</remarks>
public sealed class FileMediaPlayer : IDisposable, IAsyncDisposable
{
    readonly CancellationTokenSource stop = new();
    readonly Task worker;
    volatile ScreenFrame? latest;
    volatile bool paused, failed, audioUnavailable;
    int disposed;
    long completedLoops;
    public ScreenFrame? Latest => latest;
    public bool Paused { get => paused; set => paused = value; }
    public bool Failed => failed;
    public bool AudioUnavailable => audioUnavailable;
    public Task Completion => worker;
    public long CompletedLoops => Interlocked.Read(ref completedLoops);
    // Eight seconds of 48 kHz stereo PCM (1.5 MiB), also bounded to 4096 blocks.
    public FileMediaAudioBuffer Audio { get; } = new(retainedSamples: 48_000 * 2 * 8, monotonicAudio: true);

    /// <summary>Starts an H.264 MP4/M4V or MPEG-TS file on its own decoder thread.</summary>
    /// <param name="path">Local file, up to 128 MiB and one hour of video.</param>
    /// <param name="loop">Replay from the beginning after Drain; true for scene layers.</param>
    /// <param name="videoDecoders">Optional decoder registry. Registered H.264 decoders take priority over the platform file decoder.</param>
    public FileMediaPlayer(string path, bool loop = true, VideoCodecRegistry? videoDecoders = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        worker = Task.Factory.StartNew(() => Play(path, loop, videoDecoders ?? VideoCodecRegistry.Shared, stop.Token), CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    void Play(string path, bool loop, VideoCodecRegistry videoDecoders, CancellationToken token)
    {
        try
        {
            using var input = File.OpenRead(path);
            if (input.Length is <= 0 or > 128 * 1024 * 1024) throw new InvalidDataException();
            var mp4 = Path.GetExtension(path).Equals(".ts", StringComparison.OrdinalIgnoreCase)
                ? null : new Mp4VideoTrack(input);
            audioUnavailable = mp4?.AudioUnavailable == true;
            var clock = new Stopwatch();
            TimeSpan? start = null;
            int count = 0;
            void WaitUntil(TimeSpan target)
            {
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    if (Paused)
                    {
                        clock.Stop();
                        token.WaitHandle.WaitOne(25);
                        continue;
                    }
                    clock.Start();
                    var wait = target - clock.Elapsed;
                    if (wait <= TimeSpan.Zero) return;
                    token.WaitHandle.WaitOne(Math.Clamp((int)wait.TotalMilliseconds, 1, 25));
                }
            }
            void Frame(ScreenFrame frame, TimeSpan pts, TimeSpan duration)
            {
                start ??= pts;
                var target = pts - start.Value;
                if (target.TotalSeconds > 3600 || frame.Width > 4096 || frame.Height > 4096)
                    throw new InvalidDataException();
                WaitUntil(target);
                Audio.Present(pts);
                latest = frame;
                count++;
            }
            using var decoder = videoDecoders.CreateFileDecoder(VideoStreamCodec.H264AnnexB, Frame);
            var buffer = new byte[188 * 64];
            while (!token.IsCancellationRequested)
            {
                clock.Reset();
                count = 0;
                start = null;
                Audio.Reset();
                using var audio = new HaishinKit.Playback.FileMediaAudioDecoder(Audio, () => audioUnavailable = true);
                if (mp4 != null) mp4.Decode(decoder, audio, token);
                else
                {
                    input.Position = 0;
                    var reader = new TransportStreamReader();
                    // A TS audio PES may follow several video pictures. Decode audio as
                    // it arrives and defer compressed pictures before entering the
                    // blocking presentation callback. Bound even malformed timelines.
                    var pictures = new Queue<(byte[] Data, TimeSpan Pts, TimeSpan? Dts)>();
                    int queuedBytes = 0;
                    void SubmitPicture()
                    {
                        token.ThrowIfCancellationRequested();
                        var picture = pictures.Dequeue();
                        queuedBytes -= picture.Data.Length;
                        decoder.Push(picture.Data, picture.Pts, picture.Dts);
                    }
                    void Push(bool video, ReadOnlySpan<byte> data, TimeSpan? pts, TimeSpan? dts, bool discontinuity)
                    {
                        if (!video)
                        {
                            audio.Transport(reader.AudioType, data, pts);
                            return;
                        }
                        if (reader.VideoType != 0x1b || pts == null) throw new InvalidDataException();
                        var time = dts ?? pts.Value;
                        const int maxBytes = 8 * 1024 * 1024;
                        while (pictures.TryPeek(out var first) &&
                            (pictures.Count >= 32 || data.Length > maxBytes - queuedBytes ||
                             time - (first.Dts ?? first.Pts) >= TimeSpan.FromMilliseconds(500)))
                            SubmitPicture();
                        if (data.Length > maxBytes)
                            decoder.Push(data, pts.Value, dts);
                        else
                        {
                            pictures.Enqueue((data.ToArray(), pts.Value, dts));
                            queuedBytes += data.Length;
                        }
                    }
                    while (input.Read(buffer) is var n && n != 0)
                    {
                        token.ThrowIfCancellationRequested();
                        reader.Push(buffer.AsSpan(0, n), Push);
                    }
                    reader.Finish(Push);
                    while (pictures.Count > 0) SubmitPicture();
                }
                decoder.Drain();
                if (count == 0) throw new InvalidDataException();
                Interlocked.Increment(ref completedLoops);
                if (!loop) break;
                WaitUntil(clock.Elapsed + TimeSpan.FromMilliseconds(33));
                decoder.Reset();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException) { failed = true; }
        finally { if (token.IsCancellationRequested) { latest = null; Audio.Reset(); } }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        stop.Cancel(); latest = null;
        _ = worker.ContinueWith(_ => stop.Dispose(), TaskScheduler.Default);
    }

    public async ValueTask DisposeAsync() { Dispose(); await Completion.ConfigureAwait(false); }
}
