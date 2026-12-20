namespace HaishinKit.Mixer.Audio;

/// <summary>Bounded 100 ms FIFO for 48 kHz stereo PCM16. Mute transitions discard buffered audio.</summary>
public sealed class PcmInputBuffer
{
    readonly short[] buffer;
    int count;
    bool muted;

    public PcmInputBuffer() : this(48_000) { }

    internal PcmInputBuffer(int sampleRate) => buffer = new short[((sampleRate + 9) / 10) * 2];

    public bool Muted
    {
        get { lock (buffer) return muted; }
        set
        {
            lock (buffer)
            {
                if (muted != value) count = 0;
                muted = value;
            }
        }
    }

    public void Clear()
    {
        lock (buffer) count = 0;
    }

    public void Append(short[] samples)
    {
        ArgumentNullException.ThrowIfNull(samples);
        Append(samples.AsSpan());
    }

    internal void Append(ReadOnlySpan<short> samples)
    {
        if ((samples.Length & 1) != 0) throw new ArgumentException("Expected stereo PCM pairs.", nameof(samples));
        lock (buffer)
        {
            if (muted) return;
            int incoming = Math.Min(samples.Length, buffer.Length);
            int keep = Math.Min(count, buffer.Length - incoming);
            if (keep < count) Array.Copy(buffer, count - keep, buffer, 0, keep);
            samples[(samples.Length - incoming)..].CopyTo(buffer.AsSpan(keep));
            count = keep + incoming;
        }
    }

    public void Read(Span<short> destination)
    {
        if ((destination.Length & 1) != 0) throw new ArgumentException("Expected stereo PCM pairs.", nameof(destination));
        lock (buffer)
        {
            int take = Math.Min(count, destination.Length);
            buffer.AsSpan(0, take).CopyTo(destination);
            destination[take..].Clear();
            count -= take;
            Array.Copy(buffer, take, buffer, 0, count);
        }
    }
}
