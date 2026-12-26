namespace HaishinKit.Playback;

/// <summary>Bounded PCM buffer for file layers whose owner schedules video presentation.</summary>
// Receives the SDK's resampled 48 kHz stereo PCM on the decoder thread.
// Keep a bounded queue and read by timestamp to skip stale packets after
// a pause, a hidden layer, or a period with no preview.
public sealed class FileMediaAudioBuffer : IDecodedAudioSink
{
    readonly int retainedSamples;
    readonly bool monotonicAudio;

    /// <param name="retainedSamples">Maximum interleaved samples retained, or zero for the legacy 32-block policy. Positive budgets also have a 4096-block limit.</param>
    /// <param name="monotonicAudio">Prevent late video from rewinding consumed PCM. Reset explicitly on loop or seek.</param>
    public FileMediaAudioBuffer(int retainedSamples = 0, bool monotonicAudio = true)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(retainedSamples);
        this.retainedSamples = retainedSamples;
        this.monotonicAudio = monotonicAudio;
    }

    readonly Queue<(long At, short[] Pcm)> blocks = new();
    long? video, cursor, decodedUntil;
    int queuedSamples;
    volatile bool decoded;
    /// <summary>Whether this buffer has accepted any decoded audio.</summary>
    public bool Decoded => decoded;
    static long Samples(TimeSpan time) => (long)Math.Round(time.TotalSeconds * 48000);
    bool IDecodedAudioSink.CanObserveDecoderAudio => false;
    void IDecodedAudioSink.ObserveDecoderAudio(TimeSpan time, ReadOnlySpan<short> samples, int rate, int channels) { }
    /// <summary>Queues 48 kHz stereo PCM, taking ownership of the array. Do not modify it afterwards.</summary>
    public void AddAudio(TimeSpan time, short[] pcm)
    {
        ArgumentNullException.ThrowIfNull(pcm);
        if ((pcm.Length & 1) != 0) throw new ArgumentException("Expected stereo PCM pairs.", nameof(pcm));
        lock (blocks)
        {
            // Preserve the old 32-block policy unless a source requests a
            // sample budget. Video decoders can read ahead to reorder pictures.
            if (retainedSamples > 0 && pcm.Length > retainedSamples) return;
            while (blocks.Count >= (retainedSamples > 0 ? 4096 : 32) ||
                (retainedSamples > 0 && queuedSamples + pcm.Length > retainedSamples))
                queuedSamples -= blocks.Dequeue().Pcm.Length;
            long start = Samples(time);
            blocks.Enqueue((start, pcm));
            decodedUntil = Math.Max(decodedUntil ?? start, start + pcm.Length / 2);
            queuedSamples += pcm.Length;
            decoded = true;
        }
    }

    /// <summary>Updates the displayed video position in the source timeline.</summary>
    public void Present(TimeSpan time)
    {
        lock (blocks) video = Samples(time);
    }

    /// <summary>Discards queued PCM and resets the cursor for a loop or seek.</summary>
    public void Reset()
    {
        lock (blocks)
        {
            blocks.Clear();
            queuedSamples = 0;
            video = cursor = decodedUntil = null;
        }
    }

    /// <summary>Adds audio into interleaved 48 kHz stereo PCM with percentage gain and saturation.</summary>
    public void Mix(Span<short> pcm, int gain)
    {
        if ((pcm.Length & 1) != 0) throw new ArgumentException("Expected stereo PCM pairs.", nameof(pcm));
        ArgumentOutOfRangeException.ThrowIfNegative(gain);
        lock (blocks)
        {
            if (video == null) return;
            long target = video.Value - 1920;
            long first = cursor ?? target;
            // A slow file-video callback must not replay PCM already consumed by
            // the mixer. Loops/seeks reset this cursor explicitly via Reset().
            // Keep the pre-existing clock policy for callers that do not opt in.
            if (first < target - 4800 || (!monotonicAudio && first > target + 4800)) first = target;
            long end = first + pcm.Length / 2;
            // A file demuxer can stop decoding audio while its video callback waits.
            // Do not consume not-yet-decoded samples: doing so can keep the cursor
            // permanently ahead of a short, valid audio queue. Consumed PCM still
            // never rewinds, and explicit timestamp gaps still advance normally.
            cursor = monotonicAudio ? Math.Clamp(decodedUntil ?? first, first, end) : end;
            while (blocks.TryPeek(out var packet) && packet.At < end)
            {
                long last = packet.At + packet.Pcm.Length / 2;
                for (long sample = Math.Max(first, packet.At); sample < Math.Min(end, last); sample++)
                {
                    int src = (int)(sample - packet.At) * 2, dst = (int)(sample - first) * 2;
                    for (int c = 0; c < 2; c++)
                        pcm[dst+c] = (short)Math.Clamp(pcm[dst+c] + (long)packet.Pcm[src+c] * gain / 100,
                            short.MinValue, short.MaxValue);
                }
                if (last > end) break;
                queuedSamples -= blocks.Dequeue().Pcm.Length;
            }
        }
    }
}
