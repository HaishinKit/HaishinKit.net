using System.Collections.Concurrent;
using HaishinKit.Mixer.Devices;

namespace HaishinKit.Mixer.Audio;

/// <summary>Bounded, independently scheduled 48 kHz stereo PCM monitor for selected speaker devices.</summary>
public sealed class AudioMonitorOutput : IFormattedMediaMixerOutput, IAsyncDisposable
{
    readonly BlockingCollection<short[]> blocks;
    readonly MediaDeviceSession speaker;
    readonly SemaphoreSlim gate = new(1, 1);
    volatile bool enabled, disposed;
    public bool Enabled => enabled;
    public Task Completion => speaker.Completion;
    public Exception? LastError => enabled && speaker.Completion.IsFaulted ? speaker.Completion.Exception?.GetBaseException() : null;
    public AudioMonitorOutput(Action<MediaDevice, Func<CancellationToken, short[]>, CancellationToken>? renderer = null, int queueCapacity = 5)
    {
        if (queueCapacity is < 1 or > 64) throw new ArgumentOutOfRangeException(nameof(queueCapacity));
        blocks = new(queueCapacity);
        speaker = renderer == null ? MediaDeviceSession.Speaker(token => blocks.Take(token))
            : MediaDeviceSession.Speaker(token => blocks.Take(token), renderer);
    }
    public async Task SetAsync(MediaDevice? device)
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this); enabled = false;
            await speaker.SwitchAsync(null).ConfigureAwait(false);
            lock (blocks) while (blocks.TryTake(out _)) { }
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
        var copy = samples.ToArray();
        lock (blocks)
        {
            if (disposed || !enabled) return;
            if (blocks.TryAdd(copy)) return;
            blocks.TryTake(out _); blocks.TryAdd(copy);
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
            await speaker.DisposeAsync().ConfigureAwait(false);
            lock (blocks) blocks.Dispose();
        }
        finally { gate.Release(); }
    }
}
