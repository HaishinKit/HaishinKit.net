using HaishinKit.Mixer.Devices;

namespace HaishinKit.Mixer.Audio;

/// <summary>Mixes independently captured 48 kHz stereo microphones, saturating only after summation.</summary>
public sealed class MultiMicrophoneMixer : IDisposable
{
    readonly short[] scratch = new short[1920];
    readonly long[] sum = new long[1920];
    MicrophoneInputTrack[] active = [];
    MediaDevice? primary;

    public void ReleasePrimary(MediaDevice? mic)
    {
        if (mic == primary) return;
        primary = mic;
        foreach (var track in active)
            if (track.Device.Id == primary?.Id) track.Stop();
    }

    public void Stop()
    {
        foreach (var track in active) track.Stop();
        active = [];
        primary = null;
    }

    public void Mix(MicrophoneInputTrack[] requested, Span<short> pcm, int gain, bool muted)
    {
        ArgumentNullException.ThrowIfNull(requested);
        if (pcm.Length > scratch.Length || (pcm.Length & 1) != 0) throw new ArgumentException("Expected at most 960 stereo frames.", nameof(pcm));
        if (gain < 0 || requested.Any(track => track == null || track.Gain < 0)) throw new ArgumentOutOfRangeException(nameof(gain));
        if (!active.AsSpan().SequenceEqual(requested))
        {
            foreach (var track in active)
                if (!requested.Contains(track)) track.Stop();
            active = requested.ToArray();
        }
        if (active.Length == 0 && gain == 100) return;
        var block = scratch.AsSpan(0, pcm.Length);
        var total = sum.AsSpan(0, pcm.Length);
        total.Clear();
        Add(total, pcm, gain);
        foreach (var track in active)
            if (track.Device.Id != primary?.Id && track.Read(block, muted))
                Add(total, block, track.Gain);
        Finish(total, pcm);
    }

    // Clamp only after all tracks have been summed so opposite signals can cancel.
    static void Add(Span<long> total, ReadOnlySpan<short> samples, int gain)
    {
        for (int i = 0; i < samples.Length; i++) total[i] += (long)samples[i] * gain;
    }

    static void Finish(ReadOnlySpan<long> total, Span<short> pcm)
    {
        for (int i = 0; i < pcm.Length; i++)
            pcm[i] = (short)Math.Clamp(total[i] / 100, short.MinValue, short.MaxValue);
    }

    public void Dispose() => Stop();
}
