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
        StopTracks(active.Where(track => track.Device.Id == primary?.Id));
    }

    public void Stop()
    {
        try { StopTracks(active); }
        finally { active = []; primary = null; }
    }

    static void StopTracks(IEnumerable<MicrophoneInputTrack> tracks)
    {
        List<AggregateException>? failures = null;
        foreach (var track in tracks)
        {
            try { track.Stop(); }
            catch (AggregateException error) { (failures ??= []).Add(error); }
        }
        if (failures == null) return;
        if (failures.Count == 1) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failures[0]);
        throw new AggregateException(failures.SelectMany(error => error.InnerExceptions));
    }

    void ChangeTracks(MicrophoneInputTrack[] requested)
    {
        var next = requested.ToArray();
        try { StopTracks(active.Where(track => !next.Contains(track))); }
        catch (AggregateException)
        {
            // All removals finished. Keep the surviving tracks but do not adopt new ones.
            active = active.Where(next.Contains).ToArray();
            throw;
        }
        active = next;
    }

    public void Mix(MicrophoneInputTrack[] requested, Span<short> pcm, int gain, bool muted)
    {
        ArgumentNullException.ThrowIfNull(requested);
        if (pcm.Length > scratch.Length || (pcm.Length & 1) != 0) throw new ArgumentException("Expected at most 960 stereo frames.", nameof(pcm));
        if (gain < 0 || requested.Any(track => track == null || track.Gain < 0)) throw new ArgumentOutOfRangeException(nameof(gain));
        if (!active.AsSpan().SequenceEqual(requested)) ChangeTracks(requested);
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
