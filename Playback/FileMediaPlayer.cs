using System.Diagnostics;
using HaishinKit.Codecs;
using HaishinKit.Mixer.Screens;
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
                ? null : new Mp4VideoTrack(input, token);
            audioUnavailable = mp4?.AudioUnavailable == true;
            var clock = new Stopwatch();
            TimeSpan? start = null;
            TimeSpan remaining = default, segmentEnd = default;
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
            void AdvanceClock(TimeSpan target)
            {
                if (target > remaining) throw new InvalidDataException();
                WaitUntil(target);
                if (target > segmentEnd) segmentEnd = target;
            }
            void Frame(ScreenFrame frame, TimeSpan pts, TimeSpan duration)
            {
                token.ThrowIfCancellationRequested();
                start ??= pts;
                if (frame.Width > 4096 || frame.Height > 4096) throw new InvalidDataException();
                AdvanceClock(pts - start.Value);
                Audio.Present(pts);
                latest = frame;
                count++;
            }
            using var decoder = new FileDecoder(videoDecoders, Frame, token);
            void ResetPresentation()
            {
                clock.Reset();
                start = null;
                segmentEnd = default;
                Audio.Reset();
            }
            void PaceAudio(TimeSpan timestamp)
            {
                if (start is { } origin && Audio.Decoded)
                    AdvanceClock(timestamp - origin);
            }
            void RestartPresentation()
            {
                if (decoder.HasInput)
                {
                    if (start != null)
                    {
                        // The one-hour limit covers the whole pass, excluding pauses.
                        var hold = TimeSpan.FromMilliseconds(33);
                        remaining -= segmentEnd + hold;
                        if (remaining < TimeSpan.Zero) throw new InvalidDataException();
                        WaitUntil(clock.Elapsed + hold);
                    }
                    decoder.Reset();
                }
                ResetPresentation();
            }
            var buffer = new byte[188 * 64];
            Action onAudioError = () =>
            {
                audioUnavailable = true;
                mp4?.SkipRemainingAudio();
            };
            while (!token.IsCancellationRequested)
            {
                ResetPresentation();
                remaining = TimeSpan.FromHours(1);
                count = 0;
                using var audio = new FileMediaAudioDecoder(Audio, onAudioError);
                bool changedTrack = false;
                if (mp4 != null)
                {
                    mp4.Decode(decoder.ForInput(), audio, token, onAudioError);
                    decoder.Drain();
                }
                else
                {
                    var transport = new FileMpegTsPlayback(decoder, audio, PaceAudio, RestartPresentation, token);
                    transport.Decode(input, buffer);
                    changedTrack = transport.ChangedTrack;
                }
                if (count == 0) throw new InvalidDataException();
                Interlocked.Increment(ref completedLoops);
                if (!loop) break;
                WaitUntil(clock.Elapsed + TimeSpan.FromMilliseconds(33));
                // A custom decoder can retain the last PID's headers on Reset.
                if (changedTrack) decoder.Release();
                else if (decoder.HasInput) decoder.Reset();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException) { failed = true; }
        finally { if (token.IsCancellationRequested) { latest = null; Audio.Reset(); } }
    }

    // Keep the file decoder and all lifecycle calls on the presentation worker.
    internal sealed class FileDecoder(VideoCodecRegistry registry, VideoDecoderOutput output, CancellationToken token) : IDisposable
    {
        IVideoDecoder? current;
        bool drained;
        public bool HasInput { get; private set; }

        IVideoDecoder Get()
        {
            token.ThrowIfCancellationRequested();
            current ??= registry.CreateFileDecoder(VideoStreamCodec.H264AnnexB, output);
            token.ThrowIfCancellationRequested();
            return current;
        }

        public IVideoDecoder ForInput(AvcRestart restart = AvcRestart.None)
        {
            // The restart travels with its IDR. Earlier queued pictures and
            // delayed output still belong to the previous decoder state.
            if (restart != AvcRestart.None)
            {
                Drain();
                if (restart == AvcRestart.NewTrack) Release();
                // An Opus timeline reset may already have reset this decoder.
                else if (HasInput || current == null) Reset();
            }
            var decoder = Get();
            HasInput = true;
            drained = false;
            return decoder;
        }

        public void Drain()
        {
            // A synchronous Push or Drain may finish after cancellation
            // without a final callback to observe it.
            token.ThrowIfCancellationRequested();
            // The old segment may already have drained during a long IDR wait.
            if (HasInput && !drained)
            {
                current!.Drain(token);
                drained = true;
            }
            token.ThrowIfCancellationRequested();
        }

        public void Reset()
        {
            Get().Reset();
            HasInput = false;
            token.ThrowIfCancellationRequested();
        }

        public void Release()
        {
            var previous = current;
            current = null;
            HasInput = false;
            previous?.Dispose();
        }

        public void Dispose() => Release();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        stop.Cancel(); latest = null;
        _ = worker.ContinueWith(_ => stop.Dispose(), TaskScheduler.Default);
    }

    public async ValueTask DisposeAsync() { Dispose(); await Completion.ConfigureAwait(false); }
}
