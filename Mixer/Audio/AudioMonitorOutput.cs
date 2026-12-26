using System.Collections.Concurrent;
using HaishinKit.Mixer.Devices;

namespace HaishinKit.Mixer.Audio;

/// <summary>Bounded, independently scheduled 48 kHz stereo PCM monitor for selected speaker devices.</summary>
public sealed class AudioMonitorOutput : IFormattedMediaMixerOutput, IAsyncDisposable
{
    readonly BlockingCollection<short[]> blocks;
    readonly Queue<short[]> spare = new();
    short[]? playing;
    readonly MediaDeviceSession speaker;
    readonly SemaphoreSlim gate = new(1, 1);
    volatile bool enabled, disposed;
    public bool Enabled => enabled;
    /// <summary>The current renderer task. Keep a reference to observe its result across switches.</summary>
    public Task Completion => speaker.Completion;
    /// <summary>The selected renderer's original exception. Stopping, switching or disposing clears it.</summary>
    public Exception? LastError => enabled ? speaker.Completion.Exception?.InnerException : null;
    public AudioMonitorOutput(Action<MediaDevice, Func<CancellationToken, short[]>, CancellationToken>? renderer = null, int queueCapacity = 5)
    {
        if (queueCapacity is < 1 or > 64) throw new ArgumentOutOfRangeException(nameof(queueCapacity));
        blocks = new(queueCapacity);
        speaker = renderer == null ? MediaDeviceSession.Speaker(NextSpeakerBlock)
            : MediaDeviceSession.Speaker(token => blocks.Take(token), renderer);
    }

    // The built-in speaker finishes each block before requesting another.
    // Host renderers can retain every array they receive.
    short[] NextSpeakerBlock(CancellationToken token)
    {
        if (playing != null)
        {
            lock (blocks) spare.Enqueue(playing);
            playing = null;
        }
        return playing = blocks.Take(token);
    }

    public async Task SetAsync(MediaDevice? device)
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this); enabled = false;
            try { await speaker.SwitchAsync(null).ConfigureAwait(false); }
            finally { ClearQueue(dispose: false); }
            if (device == null) return;
            await speaker.SwitchAsync(device).ConfigureAwait(false); enabled = true;
        }
        finally { gate.Release(); }
    }
    /// <summary>Copies caller-owned PCM. Oldest queued blocks are dropped rather than blocking the mixer.</summary>
    public void Push(ReadOnlySpan<short> samples)
    {
        if (!enabled || disposed) return;
        if (samples.Length == 0 || samples.Length > 2048 || (samples.Length & 1) != 0) throw new ArgumentException("Expected at most 1024 stereo frames.", nameof(samples));
        lock (blocks)
        {
            if (disposed || !enabled) return;
            // Replace mismatched sizes to bound storage to the queue, speaker and current push.
            if (!spare.TryDequeue(out var copy) || copy.Length != samples.Length)
                copy = new short[samples.Length];
            samples.CopyTo(copy);
            if (blocks.TryAdd(copy)) return;
            if (blocks.TryTake(out var dropped)) spare.Enqueue(dropped);
            blocks.TryAdd(copy);
        }
    }
    void IMediaMixerOutput.OnVideo(TimeSpan time, ReadOnlySpan<byte> nv12, int width, int height) { }
    void IFormattedMediaMixerOutput.OnAudio(TimeSpan time, ReadOnlySpan<short> samples, MixerAudioFormat format)
    {
        if (format.SampleRate != 48000 || format.Channels != 2 || (samples.Length & 1) != 0) return;
        for (int offset = 0; offset < samples.Length; offset += 2048)
            Push(samples.Slice(offset, Math.Min(2048, samples.Length - offset)));
    }
    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (disposed) return; disposed = true; enabled = false;
            try { await speaker.DisposeAsync().ConfigureAwait(false); }
            finally { ClearQueue(dispose: true); }
        }
        finally { gate.Release(); }
    }

    // The previous renderer has exited, including when its cancellation callback threw.
    void ClearQueue(bool dispose)
    {
        lock (blocks)
        {
            while (blocks.TryTake(out _)) { }
            playing = null;
            spare.Clear();
            if (dispose) blocks.Dispose();
        }
    }
}
