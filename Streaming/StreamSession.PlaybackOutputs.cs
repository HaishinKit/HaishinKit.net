using System.Diagnostics;
using HaishinKit.Mixer;
using HaishinKit.Mixer.Screens;
using HaishinKit.Playback;

namespace HaishinKit.Streaming;

public sealed partial class StreamSession
{
    private readonly MediaOutputRegistry<IStreamPlaybackOutput> playbackOutputs = new();

    private (int SampleRate, int SamplesPerChannel)? automaticPlayback;

    /// <summary>Enables or disables automatic delivery on future connection attempts.</summary>
    /// <remarks>Configure while closed. With automatic delivery enabled, register outputs and connect;
    /// each successful connection drives output delivery until it closes. Closing waits for in-flight
    /// output callbacks. Return promptly from callbacks and avoid synchronous waits on session operations.
    /// Do not mix manual and automatic pulls.</remarks>
    public void SetAutomaticPlayback(bool enabled = true, int sampleRate = 48_000, int samplesPerChannel = 1_024)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(samplesPerChannel);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (Mode != StreamSessionMode.Playback || current is not null)
                throw new InvalidOperationException("Automatic playback can only be configured on a closed playback session.");
            automaticPlayback = enabled ? (sampleRate, samplesPerChannel) : null;
        }
    }

    /// <summary>Registers an output for the caller's playback render loop.</summary>
    /// <remarks>A registration survives reconnect and is released on disposal.</remarks>
    public void RegisterPlaybackOutput(IStreamPlaybackOutput output)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (Mode != StreamSessionMode.Playback)
                throw new InvalidOperationException("Playback outputs require a playback session.");
            playbackOutputs.Register(output);
        }
    }

    /// <summary>Unregisters an output. Delivery already in progress may finish.</summary>
    public void UnregisterPlaybackOutput(IStreamPlaybackOutput output) => playbackOutputs.Unregister(output);

    /// <summary>Reads decoded audio and video once and sends them to every registered output.</summary>
    /// <remarks>Call from a single playback render loop. Use the caller's audio sample timeline.
    /// Output callback failures are traced and do not interrupt other outputs.</remarks>
    public bool DeliverPlayback(long firstSample, int samplesPerChannel) =>
        DeliverPlayback(firstSample, samplesPerChannel, GetActivePlayback());

    private bool DeliverPlayback(long firstSample, int samplesPerChannel, Attempt? attempt,
        PlaybackVideoReader? reader = null, PlaybackAudioReader? audioReader = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(firstSample);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(samplesPerChannel);
        var outputs = playbackOutputs.Snapshot;
        if (outputs.Length == 0)
        {
            // An idle loop skips reads, so it will not see a publisher disconnect.
            reader?.Clear();
            audioReader?.Clear();
            return false;
        }
        if (attempt is null || !attempt.MediaAccess.Wait(0))
            return false;

        ScreenFrame? video;
        ScreenAudioFrame? audio;
        try
        {
            if (!ReferenceEquals(attempt, GetActivePlayback()) || attempt.Playback is not { } playback)
                return false;
            if (reader != null && audioReader != null)
            {
                audio = audioReader.Read(firstSample, samplesPerChannel);
                video = reader.Read(playback);
            }
            else
            {
                video = reader == null ? playback.GetVideo() : reader.Read(playback);
                audio = playback.GetAudio(firstSample, samplesPerChannel);
            }
        }
        finally { attempt.MediaAccess.Release(); }

        if (video is null && audio is null)
        {
            audioReader?.Clear();
            return false;
        }
        if (!ReferenceEquals(attempt, GetActivePlayback()))
            return false;

        foreach (var output in outputs)
        {
            if (video is not null)
            {
                if (!ReferenceEquals(attempt, GetActivePlayback()))
                    break;
                try
                {
                    if (output is IBufferedVideoOutput buffered && reader?.HasStableIdentity(video) == true)
                        buffered.OnBufferedVideo(video);
                    else
                        output.OnVideo(video);
                }
                catch (Exception error) { Trace.TraceWarning("Playback video output failed ({0}).", error.GetType().Name); }
            }
            if (audio is { } frame)
            {
                if (!ReferenceEquals(attempt, GetActivePlayback()))
                    break;
                try { output.OnAudio(firstSample, frame); }
                catch (Exception error) { Trace.TraceWarning("Playback audio output failed ({0}).", error.GetType().Name); }
            }
        }
        return true;
    }

    /// <summary>Delivers registered outputs at the decoded audio cadence until the open attempt ends.</summary>
    /// <remarks>This opt-in loop starts at sample zero and skips overdue blocks. Do not call manual playback delivery or audio pulls
    /// concurrently. Use the actual decoded sample rate for custom transports. Cancellation stops the loop.</remarks>
    public async Task RunPlaybackAsync(int sampleRate = 48_000, int samplesPerChannel = 1_024,
        CancellationToken cancellation = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(samplesPerChannel);
        if (Mode != StreamSessionMode.Playback || GetActivePlayback() is not { } attempt)
            throw new InvalidOperationException("An open playback attempt is required.");
        cancellation.ThrowIfCancellationRequested();
        lock (gate)
        {
            if (automaticPlayback is not null)
                throw new InvalidOperationException("Automatic playback is enabled for this session.");
        }
        await RunPlaybackLoopAsync(attempt, sampleRate, samplesPerChannel, cancellation).ConfigureAwait(false);
    }

    private async Task RunPlaybackLoopAsync(Attempt attempt, int sampleRate, int samplesPerChannel,
        CancellationToken cancellation)
    {
        if (Interlocked.CompareExchange(ref attempt.PlaybackLoopRunning, 1, 0) != 0)
            throw new InvalidOperationException("A playback loop is already running.");

        try
        {
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            // Only this loop advances the reader and rewrites PCM, after all callbacks return.
            var reader = new PlaybackVideoReader();
            var audioReader = attempt.Playback is IManagedPlaybackClock managed ? new PlaybackAudioReader(managed) : null;
            var clock = Stopwatch.StartNew();
            long nextSample = 0;
            while (ReferenceEquals(attempt, GetActivePlayback()))
            {
                cancellation.ThrowIfCancellationRequested();
                double elapsedSeconds = clock.Elapsed.TotalSeconds;
                double delayMilliseconds = (nextSample / (double)sampleRate - elapsedSeconds) * 1000;
                if (delayMilliseconds > 0)
                {
                    var tick = Task.Delay((int)Math.Clamp(Math.Ceiling(delayMilliseconds), 1, 1000), cancellation);
                    if (await Task.WhenAny(tick, attempt.Stop.Task, attempt.TransportCompletion!).ConfigureAwait(false) != tick)
                        break;
                    await tick.ConfigureAwait(false);
                    continue;
                }

                long currentBlock = (long)(elapsedSeconds * sampleRate / samplesPerChannel);
                long firstSample = Math.Max(nextSample, currentBlock * samplesPerChannel);
                DeliverPlayback(firstSample, samplesPerChannel, attempt, reader, audioReader);
                nextSample = firstSample + samplesPerChannel;
            }
        }
        finally { Volatile.Write(ref attempt.PlaybackLoopRunning, 0); }
    }

    private Attempt? GetActivePlayback()
    {
        lock (gate)
        {
            return state == StreamSessionReadyState.Open &&
                current is { TransportCompletion.IsCompleted: false, Stop.Task.IsCompleted: false } attempt
                ? attempt : null;
        }
    }
}
