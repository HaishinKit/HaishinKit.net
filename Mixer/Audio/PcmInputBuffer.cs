namespace HaishinKit.Mixer.Audio;

/// <summary>Bounded 100 ms FIFO for 48 kHz stereo PCM16. Mute transitions discard buffered audio.</summary>
public sealed class PcmInputBuffer
{
    readonly short[] buffer;
    int head, count;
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
                if (muted != value) head = count = 0;
                muted = value;
            }
        }
    }

    public void Clear()
    {
        lock (buffer) head = count = 0;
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
            if (samples.Length > buffer.Length) samples = samples[^buffer.Length..];
            int tail = (head + count) % buffer.Length;
            int first = Math.Min(samples.Length, buffer.Length - tail);
            samples[..first].CopyTo(buffer.AsSpan(tail));
            samples[first..].CopyTo(buffer);
            count += samples.Length;
            if (count > buffer.Length)
            {
                // The write overwrote the oldest samples. The new tail is also the head.
                head = (tail + samples.Length) % buffer.Length;
                count = buffer.Length;
            }
        }
    }

    public void Read(Span<short> destination)
    {
        if ((destination.Length & 1) != 0) throw new ArgumentException("Expected stereo PCM pairs.", nameof(destination));
        lock (buffer)
        {
            int take = Math.Min(count, destination.Length);
            int first = Math.Min(take, buffer.Length - head);
            buffer.AsSpan(head, first).CopyTo(destination);
            buffer.AsSpan(0, take - first).CopyTo(destination[first..]);
            destination[take..].Clear();
            head = (head + take) % buffer.Length;
            count -= take;
        }
    }
}
