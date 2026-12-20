using HaishinKit.Mixer;
using HaishinKit.Mixer.Audio;

namespace HaishinKit.Streaming.Rtmp;

// Native encoders must be created, used and disposed on one thread. The source
// mixer only copies timed input to this publication's bounded queue.
internal sealed class RtmpMixerPublication(MediaMixer mixer, MediaMixerEncoding[] candidates, RtmpStream.Route route)
    : IMediaTrackOutput
{
    private readonly MediaSendQueue queue = new(mixer.Width, mixer.Height) { AllowCleanTransportStop = true };
    private readonly MixerAudioFormat pcm = mixer.AudioFormat ?? new(48_000, 2);

    private MediaMixerOutput? encoder;
    public bool AcceptsVideoTrack(byte id) => encoder?.AcceptsVideoTrack(id) == true;
    public bool AcceptsAudioTrack(byte id) => encoder?.AcceptsAudioTrack(id) == true;
    public void OnVideoTrack(byte id, TimeSpan time, ReadOnlySpan<byte> pixels, int width, int height) =>
        queue.VideoTrack(id, time, pixels);
    public void OnAudioTrack(byte id, TimeSpan time, ReadOnlySpan<short> samples, MixerAudioFormat format)
    {
        if (format.SampleRate != pcm.SampleRate || format.Channels != 2)
        {
            route.Complete(new ArgumentException("Expected stereo audio at the RTMP sample rate."));
            return;
        }
        queue.AudioTrack(id, time, samples);
    }

    public Task Completion { get; private set; } = Task.CompletedTask;
    public MediaMixerEncoding? SelectedEncoding { get; private set; }

    public Task StartAsync(CancellationToken cancellation)
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Completion = Task.Factory.StartNew(() => Run(ready, cancellation), CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
        // Initialization errors reach the caller after the worker releases its resources.
        return Task.WhenAny(ready.Task, Completion).Unwrap();
    }

    public void Drain() => queue.Drain();

    void IMediaMixerOutput.OnVideo(TimeSpan time, ReadOnlySpan<byte> pixels, int width, int height) =>
        queue.Video(time, pixels);

    void IFormattedMediaMixerOutput.OnAudio(TimeSpan time, ReadOnlySpan<short> samples, MixerAudioFormat format)
    {
        if (format != pcm)
        {
            route.Complete(new ArgumentException("The mixed audio must match the RTMP encoder's PCM format."));
            return;
        }
        if (!samples.IsEmpty) queue.Audio(time, samples);
    }

    private void Run(TaskCompletionSource ready, CancellationToken cancellation)
    {
        try { RunCore(ready, cancellation); }
        catch (RtmpChunks.StreamClosedException) when (ready.Task.IsCompletedSuccessfully && route.ClosedNormally)
        {
            // A normal server stop overtook an encoded packet or the final drain. Do not
            // suppress encoder, queue overflow or network failures during shutdown.
        }
    }

    private void RunCore(TaskCompletionSource ready, CancellationToken cancellation)
    {
        using var ownedQueue = queue;
        using var lifetime = new CancellationTokenSource();
        using var output = OpenOutput(cancellation, lifetime);
        cancellation.ThrowIfCancellationRequested();

        // The queue can be asleep with no input when the server closes this stream.
        var transport = output.TransportCompletion;
        _ = transport.ContinueWith(static (_, state) => ((MediaSendQueue)state!).Stop(), queue,
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        encoder = output;
        mixer.RegisterOutput(this);
        try
        {
            ready.SetResult();
            queue.Send(output, transport, pcm, lifetime, Timeout.InfiniteTimeSpan, static _ => { });
        }
        finally
        {
            mixer.UnregisterOutput(this);
            // Preserve the actual server error even if a packet raced with transport closure.
            if (transport.IsCompleted) transport.GetAwaiter().GetResult();
        }
    }

    private MediaMixerOutput OpenOutput(CancellationToken cancellation, CancellationTokenSource lifetime)
    {
        // StartPublishing keeps its token for live sends. Disconnect the caller's
        // startup cancellation before reporting readiness to PublishAsync.
        using var startup = cancellation.UnsafeRegister(static state => ((CancellationTokenSource)state!).Cancel(), lifetime);
        foreach (var input in candidates[0].VideoInputs)
            if (input.Width != mixer.Width || input.Height != mixer.Height)
                throw new ArgumentException("Attached RTMP video inputs must match the mixer canvas.");
        var encoderMixer = new MediaMixer(mixer.Width, mixer.Height, null, pcm);
        // Initialize the actual local encoders instead of opening probe sessions. The
        // session factory runs only after both encoders are ready. Once it runs, this
        // attempt owns the route and must not retry a rejection or a transport error.
        bool opening = false;
        StreamSession CreateSession(StreamPublishFormat format)
        {
            opening = true;
            return new StreamSession(() => new RtmpStreamSession(route) { ColorInfo = route.ColorInfo }, format);
        }

        for (int i = 0; ; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            try
            {
                var output = MediaMixerOutput.StartPublishing(encoderMixer, CreateSession, candidates[i], lifetime.Token);
                SelectedEncoding = candidates[i];
                return output;
            }
            catch (Exception error) when (!opening && i + 1 < candidates.Length &&
                error is not (OutOfMemoryException or OperationCanceledException))
            {
                // This codec pair could not initialize with the requested mixer settings.
            }
        }
    }
}
