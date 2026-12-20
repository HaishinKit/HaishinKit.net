using System.Runtime.InteropServices;

namespace HaishinKit.Mixer.Audio;

/// <summary>Renders independent stereo mixes from the same time-aligned block of PCM16 inputs.</summary>
/// <remarks>Use on one audio thread. Begin a block, add each source once, then mix any number
/// of buses before beginning the next block. Inputs must share a sample rate and frame count.
/// Scratch storage is reused up to the largest number of simultaneous inputs seen.</remarks>
public sealed class AudioBusMixer
{
    readonly int frames;
    readonly List<short[]> buffers = [];
    readonly List<(ulong Groups, AudioTrack Track)> inputs = [];
    readonly List<AudioTrack> selected = [];

    public AudioBusMixer(int frames)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(frames);
        this.frames = frames;
    }

    /// <summary>Drops all inputs from the previous block, including sources that stopped.</summary>
    public void BeginBlock() => inputs.Clear();

    /// <summary>Copies one interleaved mono or stereo block so capture scratch can immediately be reused.
    /// Each bit in groups identifies a selectable group of inputs.</summary>
    public void Add(ulong groups, ReadOnlySpan<short> samples, int channels, float gain = 1, bool muted = false)
    {
        if (channels is not (1 or 2) || samples.Length != (long)frames * channels)
            throw new ArgumentException("Expected a complete mono or stereo block.", nameof(samples));
        if (!float.IsFinite(gain) || gain < 0) throw new ArgumentOutOfRangeException(nameof(gain));
        if (muted || gain == 0 || groups == 0) return;

        if (inputs.Count == buffers.Count) buffers.Add(new short[checked(frames * 2)]);
        short[] buffer = buffers[inputs.Count];
        samples.CopyTo(buffer);
        inputs.Add((groups, new(buffer.AsMemory(0, samples.Length), channels, gain)));
    }

    /// <summary>Includes each input matching any selected group once. Unpopulated buses render silence.</summary>
    public void Mix(ulong groups, Span<short> stereo, bool muted = false)
    {
        if (stereo.Length != (long)frames * 2)
            throw new ArgumentException("Expected a complete stereo block.", nameof(stereo));
        selected.Clear();
        foreach (var input in inputs)
            if ((input.Groups & groups) != 0) selected.Add(input.Track);
        StereoAudioMixer.Mix(CollectionsMarshal.AsSpan(selected), stereo, muted || selected.Count == 0);
    }
}
