using System.Runtime.InteropServices;
using HaishinKit.Mixer.Devices;
using NAudio.Wave;

sealed class AudioMonitor : IAsyncDisposable
{
    readonly BufferedWaveProvider buffer = new(new WaveFormat(48000, 16, 2))
    {
        BufferDuration = TimeSpan.FromMilliseconds(200),
        DiscardOnBufferOverflow = true
    };
    WaveOutEvent? output;
    public volatile bool Enabled;
    public string? Error => Enabled && output?.PlaybackState == PlaybackState.Stopped ? "音声出力が停止しました" : null;

    public Task SetAsync(MediaDevice? device)
    {
        SetEnabled(device != null);
        return Task.CompletedTask;
    }

    public void SetEnabled(bool enabled)
    {
        Enabled = false;
        output?.Dispose();
        output = null;
        buffer.ClearBuffer();
        if (enabled)
        {
            var next = new WaveOutEvent { DesiredLatency = 100 };
            try
            {
                next.Init(buffer);
                next.Play();
            }
            catch
            {
                next.Dispose();
                throw;
            }
            output = next;
            Enabled = true;
        }
    }

    public void Push(short[] samples) =>
        buffer.AddSamples(MemoryMarshal.AsBytes(samples.AsSpan()).ToArray(), 0, samples.Length * 2);

    public ValueTask DisposeAsync() => new(SetAsync(null));
}
