using System.Buffers;
using HaishinKit.Mixer.Audio;

namespace HaishinKit.Mixer;

public sealed partial class MediaMixer
{
    private sealed record AudioBus(byte TrackId, HashSet<int> Inputs);
    private volatile AudioBus[] audioBuses = [];

    /// <summary>Configures an independent stereo mix for outputs accepting this nonzero track ID.</summary>
    /// <remarks>Timed MixAudio calls select zero-based positions in the supplied span. TryMixAttachedAudio
    /// selects the original AttachAudio track numbers, even when other inputs are unavailable.
    /// The selection is copied. An empty or unavailable selection sends silence on the program clock.
    /// Each source contributes once, with its existing gain, channel routing and mute.</remarks>
    public void SetAudioBus(byte trackId, params int[] inputTracks)
    {
        ArgumentOutOfRangeException.ThrowIfZero(trackId);
        ArgumentNullException.ThrowIfNull(inputTracks);
        var inputs = new HashSet<int>(inputTracks);
        foreach (int input in inputs)
            ArgumentOutOfRangeException.ThrowIfNegative(input, nameof(inputTracks));

        lock (inputsGate)
            audioBuses = [.. audioBuses.Where(bus => bus.TrackId != trackId), new(trackId, inputs)];
    }

    /// <summary>Stops subsequent deliveries of this mix. A block in progress may still deliver it.</summary>
    public void RemoveAudioBus(byte trackId)
    {
        ArgumentOutOfRangeException.ThrowIfZero(trackId);
        lock (inputsGate)
            audioBuses = audioBuses.Where(bus => bus.TrackId != trackId).ToArray();
    }

    private volatile MixerAudioFormat? stereoBusFormat;
    private void DeliverAudioBuses(IMediaMixerOutput[] outputs, AudioBus[] buses,
        ReadOnlySpan<AudioTrack> inputs, ReadOnlySpan<int> inputIds, bool muted, int frames,
        TimeSpan presentationTime, int sampleRate, MixerAudioFormat? format)
    {
        // Rent only when a registered output has opted in. Render each bus once for all subscribers.
        AudioTrack[]? selected = null;
        short[]? buffer = null;
        try
        {
            foreach (var bus in buses)
            {
                bool rendered = false;
                foreach (var output in outputs)
                {
                    if (output is not IMediaTrackOutput sink || !sink.AcceptsAudioTrack(bus.TrackId)) continue;
                    if (!rendered)
                    {
                        if (format?.Channels != 2)
                        {
                            var cached = stereoBusFormat;
                            format = cached?.SampleRate == sampleRate ? cached : stereoBusFormat = new(sampleRate, 2);
                        }
                        selected ??= ArrayPool<AudioTrack>.Shared.Rent(inputs.Length);
                        buffer ??= ArrayPool<short>.Shared.Rent(checked(frames * 2));
                        int count = 0;
                        for (int i = 0; i < inputs.Length; i++)
                            if (bus.Inputs.Contains(inputIds.IsEmpty ? i : inputIds[i]))
                                selected[count++] = inputs[i];
                        StereoAudioMixer.Mix(selected.AsSpan(0, count), buffer.AsSpan(0, frames * 2), muted || count == 0);
                        rendered = true;
                    }
                    sink.OnAudioTrack(bus.TrackId, presentationTime, buffer.AsSpan(0, frames * 2), format!);
                }
            }
        }
        finally
        {
            if (buffer != null) ArrayPool<short>.Shared.Return(buffer);
            if (selected != null) ArrayPool<AudioTrack>.Shared.Return(selected, clearArray: true);
        }
    }
}
