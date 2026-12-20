namespace HaishinKit.Mixer.Audio;

/// <summary>The sample rate and channel count of a fixed-format PCM16 mixer output.</summary>
public sealed record MixerAudioFormat
{
    public MixerAudioFormat(int sampleRate, int channels)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        if (channels is not (1 or 2))
            throw new ArgumentOutOfRangeException(nameof(channels), "Use one or two output channels.");
        SampleRate = sampleRate;
        Channels = channels;
    }

    public int SampleRate { get; }
    public int Channels { get; }
}
