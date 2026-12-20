namespace HaishinKit.Mixer.Audio;

/// <summary>A time-aligned PCM16 audio block with gain, mute and output channel routing.</summary>
/// <remarks>A channel index of -1 silences that output. Mono uses index 0 for both outputs by default.</remarks>
public readonly record struct AudioTrack(
    ReadOnlyMemory<short> Samples,
    int Channels,
    float Gain = 1,
    bool Muted = false,
    int? LeftChannel = null,
    int? RightChannel = null);

internal static class StereoAudioMixer
{
    public static void Mix(ReadOnlySpan<AudioTrack> tracks, Span<short> stereo, bool muted = false, int outputChannels = 2)
    {
        if (stereo.Length % outputChannels != 0)
            throw new ArgumentException("Stereo output must have an even number of samples.", nameof(stereo));

        int frameCount = stereo.Length / outputChannels;
        foreach (AudioTrack track in tracks)
        {
            if (track.Channels < 1 || track.Samples.Length != (long)frameCount * track.Channels ||
                !float.IsFinite(track.Gain) || track.Gain < 0)
                throw new ArgumentException("Each track must supply a complete PCM block and a finite, nonnegative gain.", nameof(tracks));
            ValidateChannel(track.LeftChannel, track.Channels);
            ValidateChannel(track.RightChannel, track.Channels);
            if (track.Samples.Span.Overlaps(stereo))
                throw new ArgumentException("Input and output audio buffers must be separate.", nameof(stereo));
        }

        if (muted)
        {
            stereo.Clear();
            return;
        }

        for (int frame = 0; frame < frameCount; frame++)
        {
            double left = 0;
            double right = 0;
            foreach (AudioTrack track in tracks)
            {
                if (track.Muted || track.Gain == 0)
                    continue;
                ReadOnlySpan<short> samples = track.Samples.Span;
                int offset = frame * track.Channels;
                int l = track.LeftChannel ?? 0;
                int r = track.RightChannel ?? Math.Min(1, track.Channels - 1);
                if (l >= 0)
                    left += samples[offset + l] * (double)track.Gain;
                if (r >= 0)
                    right += samples[offset + r] * (double)track.Gain;
            }

            if (outputChannels == 1)
            {
                stereo[frame] = Saturate((left + right) / 2);
            }
            else
            {
                stereo[2 * frame] = Saturate(left);
                stereo[2 * frame + 1] = Saturate(right);
            }
        }
    }

    private static void ValidateChannel(int? channel, int count)
    {
        if (channel is < -1 || channel >= count)
            throw new ArgumentOutOfRangeException(nameof(channel), "Channel index is outside the track.");
    }

    private static short Saturate(double value) =>
        (short)Math.Clamp(Math.Round(value), short.MinValue, short.MaxValue);
}
