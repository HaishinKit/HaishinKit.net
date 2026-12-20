using System.Diagnostics;
using HaishinKit.Mixer;
using HaishinKit.Streaming;
using HaishinKit.Mixer.Screens;

namespace RtmpMonitor;

// Snapshot all options before connecting. Each output owns its mixer and audio cursor.
internal sealed record Publisher(string Url, ProgramFormat Format, VideoStreamCodec Video, AudioStreamCodec Audio, bool SimulateAudioGap = false)
{
    public Task RunAsync(ProgramMixer source, IProgress<ConnectionStatistics?> progress,
        IProgress<int> localPort, CancellationToken token) =>
        Task.Factory.StartNew(() => Publish(source, progress, localPort, token), token,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);

    // Encoders must be opened, rendered and closed on the same thread.
    private void Publish(ProgramMixer source, IProgress<ConnectionStatistics?> progress,
        IProgress<int> localPort, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var mixer = new MediaMixer(Format.Width, Format.Height, null, new(48000, 2));
        var encoding = new MediaMixerEncoding(Format.FrameRate, Format.VideoBitrate, Format.AudioBitrate, Audio)
        {
            VideoCodec = Video,
            AdaptVideoBitrate = true,
            GopSize = (uint)Format.FrameRate * 2
        };
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(token);
        startup.CancelAfter(TimeSpan.FromSeconds(20));
        StreamSession CreateSession(StreamPublishFormat format)
        {
            var session = StreamSessionFactory.CreatePublishingSession(Url, format);
            if (Url.StartsWith("srt:", StringComparison.OrdinalIgnoreCase))
            {
                // A listener binds before StartPublishing returns. Never block the lifecycle worker.
                session.ReadyStateChanged += (_, state) =>
                {
                    if (state == StreamSessionReadyState.Connecting)
                        _ = ReportPortAsync(session, localPort);
                };
            }
            return session;
        }
        using var output = MediaMixerOutput.StartPublishing(mixer, CreateSession, encoding, startup.Token);
        startup.CancelAfter(Timeout.Infinite);
        using var feed = source.Subscribe();
        mixer.AttachVideo(0, _ => source.Latest, new ScreenPlacement(0, 0, Format.Width, Format.Height, Fit: true));
        mixer.AttachAudio(0, (_, count) => feed.ReadFrame(count));
        mixer.StartRunning();
        try { Render(mixer, output, progress, token); }
        finally { mixer.StopRunning(); }
    }

    private static async Task ReportPortAsync(StreamSession session, IProgress<int> localPort)
    {
        // Closing before bind completes the endpoint task with null.
        if (await session.WaitForLocalEndpointAsync().ConfigureAwait(false) is { Port: > 0 } endpoint)
            localPort.Report(endpoint.Port);
    }

    private void Render(MediaMixer mixer, MediaMixerOutput output, IProgress<ConnectionStatistics?> progress,
        CancellationToken token)
    {
        var pixels = new byte[mixer.VideoFrameBytes];
        int block = Audio == AudioStreamCodec.Opus ? 960 : 1024;
        var samples = new short[block * 2];
        var clock = Stopwatch.StartNew();
        long frame = 0, sample = 0, nextReport = 0;
        var paused = TimeSpan.Zero;
        while (!token.IsCancellationRequested)
        {
            if (output.TransportCompletion.IsCompleted)
            {
                output.TransportCompletion.GetAwaiter().GetResult();
                throw new IOException("Disconnected");
            }
            var video = TimeSpan.FromTicks(ProgramMixer.Rescale(frame, Format.FrameRate, TimeSpan.TicksPerSecond));
            var audio = TimeSpan.FromTicks(ProgramMixer.Rescale(sample, 48000, TimeSpan.TicksPerSecond));
            var delay = (video <= audio ? video : audio) + paused - clock.Elapsed;
            if (delay.TotalMilliseconds < -200) paused -= delay;
            if (delay > TimeSpan.Zero && token.WaitHandle.WaitOne(delay)) break;
            if (video <= audio)
                mixer.TryMixAttachedVideo(frame++, pixels, video);
            else
            {
                // Exercise timestamp recovery in --smoke without disturbing the shared mixer.
                if (!SimulateAudioGap || sample is < 28_800 or >= 33_600)
                    mixer.TryMixAttachedAudio(sample, samples, audio);
                sample += block;
            }
            if (clock.ElapsedMilliseconds < nextReport) continue;
            progress.Report(output.Session.GetStatistics(true));
            nextReport = clock.ElapsedMilliseconds + 500;
        }
    }
}
