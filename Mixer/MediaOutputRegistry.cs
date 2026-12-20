using HaishinKit.Mixer.Audio;

namespace HaishinKit.Mixer;

/// <summary>Receives timestamped, mixed PCM16 stereo and NV12 video.</summary>
/// <remarks>Copy a buffer before returning if it must outlive the callback.</remarks>
public interface IMediaMixerOutput
{
    void OnVideo(TimeSpan presentationTime, ReadOnlySpan<byte> nv12, int width, int height);
    void OnAudio(TimeSpan presentationTime, ReadOnlySpan<short> stereo, int sampleRate);
}

/// <summary>Receives mixed audio with its PCM16 channel count and sample rate.</summary>
public interface IFormattedMediaMixerOutput : IMediaMixerOutput
{
    void OnAudio(TimeSpan presentationTime, ReadOnlySpan<short> samples, MixerAudioFormat format);

    void IMediaMixerOutput.OnAudio(TimeSpan presentationTime, ReadOnlySpan<short> stereo, int sampleRate) =>
        OnAudio(presentationTime, stereo, new MixerAudioFormat(sampleRate, channels: 2));
}

internal sealed class MediaOutputRegistry<T> where T : class
{
    private readonly object gate = new();
    private T[] outputs = [];

    public T[] Snapshot => Volatile.Read(ref outputs);

    public void Register(T output)
    {
        ArgumentNullException.ThrowIfNull(output);
        lock (gate)
        {
            if (Array.FindIndex(outputs, item => ReferenceEquals(item, output)) < 0)
                Volatile.Write(ref outputs, [.. outputs, output]);
        }
    }

    public void Unregister(T output)
    {
        ArgumentNullException.ThrowIfNull(output);
        lock (gate)
        {
            int index = Array.FindIndex(outputs, item => ReferenceEquals(item, output));
            if (index >= 0)
                Volatile.Write(ref outputs, [.. outputs.AsSpan(0, index), .. outputs.AsSpan(index + 1)]);
        }
    }

    public void Clear()
    {
        lock (gate)
            Volatile.Write(ref outputs, []);
    }
}
