using System.Collections.Concurrent;
using HaishinKit.Mixer.Devices;

sealed class AudioMonitor : IAsyncDisposable
{
    readonly BlockingCollection<short[]> blocks = new(5);
    readonly MediaDeviceSession speaker;
    public volatile bool Enabled;
    public string? Error => Enabled ? speaker.Completion.Exception?.GetBaseException().Message : null;

    public AudioMonitor() => speaker = MediaDeviceSession.Speaker(token => blocks.Take(token));

    public async Task SetAsync(MediaDevice? device)
    {
        Enabled = false;
        await speaker.SwitchAsync(null);
        while (blocks.TryTake(out _)) { }
        if (device == null) return;
        await speaker.SwitchAsync(device);
        Enabled = true;
    }

    public void Push(short[] samples)
    {
        if (blocks.TryAdd(samples)) return;
        blocks.TryTake(out _);
        blocks.TryAdd(samples);
    }

    public async ValueTask DisposeAsync()
    {
        Enabled = false;
        await speaker.DisposeAsync();
        blocks.Dispose();
    }
}
