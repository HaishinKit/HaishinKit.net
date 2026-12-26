using HaishinKit.Mixer.Screens;
using HaishinKit.Mixer.Graphics;
using System.Buffers;
using HaishinKit.Mixer.Audio;
using HaishinKit.Mixer.Video;

namespace HaishinKit.Mixer;

public sealed partial class MediaMixer
{
    private readonly object inputsGate = new();
    private sealed record AudioInput(int Track, ScreenObject Item, Pcm16RateConverter? Converter);

    private readonly SortedDictionary<int, AudioInput> audioInputs = [];
    private readonly SortedDictionary<int, ScreenObject> videoInputs = [];
    private object? run;

    /// <summary>Whether registered inputs can be pulled by the caller's render loop.</summary>
    public bool IsRunning => Volatile.Read(ref run) is not null;

    public bool HasAudio { get { lock (inputsGate) return audioInputs.Count != 0; } }
    public bool HasVideo { get { lock (inputsGate) return videoInputs.Count != 0; } }

    /// <summary>Replaces the PCM source on this track, or detaches it when source is null.</summary>
    /// <remarks>Sources remain caller-owned. Already-running pulls can still use the previous source.</remarks>
    public void AttachAudio(int track, ScreenAudioSource? source, float gain = 1, bool muted = false,
        int? leftChannel = null, int? rightChannel = null) =>
        AttachAudio(track, source, null, gain, muted, leftChannel, rightChannel);

    /// <summary>Attaches PCM16 at its own sample rate to a fixed-format mixer.</summary>
    /// <remarks>Use rates from 8 to 192 kHz. Sample positions are relative to the same time zero at the
    /// source rate. The resampler can ask for overlapping windows, including frames ahead of the playhead.
    /// The source returns a complete requested block, or null when unavailable. Calls remain pull-based.
    /// Passing a null source detaches the track.</remarks>
    public void AttachAudioAtSampleRate(int track, int sourceSampleRate, ScreenAudioSource? source, float gain = 1,
        bool muted = false, int? leftChannel = null, int? rightChannel = null) =>
        AttachAudio(track, source, source is null ? null : CreateAudioConverter(sourceSampleRate),
            gain, muted, leftChannel, rightChannel);

    internal Pcm16RateConverter? CreateAudioConverter(int sourceSampleRate)
    {
        const int minRate = 8_000, maxRate = 192_000;
        ArgumentOutOfRangeException.ThrowIfLessThan(sourceSampleRate, minRate);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(sourceSampleRate, maxRate);
        int outputRate = RequireAudioFormat().SampleRate;
        if (outputRate is < minRate or > maxRate)
            throw new InvalidOperationException("Rate conversion requires a mixer output rate from 8 to 192 kHz.");
        return outputRate == sourceSampleRate ? null : new Pcm16RateConverter(sourceSampleRate, outputRate);
    }

    internal void AttachAudio(int track, ScreenAudioSource? source, Pcm16RateConverter? converter, float gain,
        bool muted, int? leftChannel, int? rightChannel)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(track);
        if (source is not null && (!float.IsFinite(gain) || gain < 0))
            throw new ArgumentOutOfRangeException(nameof(gain));

        lock (inputsGate)
        {
            if (source is null)
                audioInputs.Remove(track);
            else
                audioInputs[track] = new(track, new ScreenObject(Guid.Empty, "", default, Audio: source, Gain: gain,
                    AudioMuted: muted, LeftChannel: leftChannel, RightChannel: rightChannel), converter);
            audioSnapshot = [.. audioInputs.Values];
        }
    }

    /// <summary>Updates the gain and mute of a registered audio track without reattaching its source.</summary>
    /// <returns>True if the track was registered. Changes apply to subsequent pulls.</returns>
    public bool TrySetAudioTrackMix(int track, float gain = 1, bool muted = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(track);
        if (!float.IsFinite(gain) || gain < 0)
            throw new ArgumentOutOfRangeException(nameof(gain));

        lock (inputsGate)
        {
            if (!audioInputs.TryGetValue(track, out var input))
                return false;

            audioInputs[track] = input with { Item = input.Item with { Gain = gain, AudioMuted = muted } };
            audioSnapshot = [.. audioInputs.Values];
            return true;
        }
    }

    /// <summary>Replaces the video source on this track, or detaches it when source is null.</summary>
    /// <remarks>Layers with the same Z index are rendered in ascending track order.</remarks>
    public void AttachVideo(int track, ScreenVideoSource? source, ScreenPlacement? placement = null,
        int zIndex = 0, byte opacity = 255)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(track);
        lock (inputsGate)
        {
            SetVideo(track, source, placement ?? new ScreenPlacement(0, 0, Width, Height), zIndex, opacity);
            UpdateVideoSnapshot();
        }
    }

    /// <summary>Attaches track zero with centered aspect-fill placement, or detaches it when source is null.</summary>
    public void AttachPrimaryVideo(ScreenVideoSource? source) =>
        AttachVideo(0, source, ScreenPlacement.AspectFill(0, 0, Width, Height));

    /// <summary>Atomically replaces the specified tracks using default placement and opacity. Null values detach.</summary>
    public void AttachVideos(IReadOnlyDictionary<int, ScreenVideoSource?> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        var entries = sources.ToArray();
        foreach (var entry in entries)
            ArgumentOutOfRangeException.ThrowIfNegative(entry.Key, "track");

        lock (inputsGate)
        {
            foreach (var (track, source) in entries)
                SetVideo(track, source, new ScreenPlacement(0, 0, Width, Height), 0, 255);
            UpdateVideoSnapshot();
        }
    }

    private void SetVideo(int track, ScreenVideoSource? source, ScreenPlacement placement, int zIndex, byte opacity)
    {
        if (source is null)
            videoInputs.Remove(track);
        else
            videoInputs[track] = new ScreenObject(Guid.Empty, "", placement, Video: source, ZIndex: zIndex, Opacity: opacity);
    }

    private AudioInput[] audioSnapshot = [];
    private ScreenObject[] videoSnapshot = [];

    private void UpdateVideoSnapshot() => videoSnapshot = videoInputs.Values.OrderBy(input => input.ZIndex).ToArray();

    /// <summary>Allows registered-input rendering. The caller continues to supply the clock and own capture resources.</summary>
    public void StartRunning()
    {
        lock (inputsGate)
        {
            if (run is null)
                Volatile.Write(ref run, new object());
        }
    }

    /// <summary>Stops new registered-input pulls while retaining track and output registrations.</summary>
    /// <remarks>A call already in progress may still invoke sources or outputs. Stop the render loop before freeing them.</remarks>
    public void StopRunning()
    {
        lock (inputsGate)
            Volatile.Write(ref run, null);
    }

    /// <summary>Pulls registered video at a frame index, mixes it, and delivers the result to registered outputs.</summary>
    /// <returns>False when stopped or when the delivery check observes a different run. In-flight rendering can still update destination.</returns>
    public bool TryMixAttachedVideo(long frameIndex, Span<byte> destination, TimeSpan presentationTime) =>
        PullVideo(frameIndex, destination, presentationTime, false, out _);

    /// <summary>Delivers attached SDR inputs and transfers a native preview to the caller when available.</summary>
    /// <remarks>Dispose a non-null preview. Only read fallback when this returns true and preview is null.
    /// Host inputs use the normal compositor. Inputs are resolved once even on GPU fallback.</remarks>
    public bool TryMixAttachedGpuVideo(long frameIndex, Span<byte> fallback, TimeSpan presentationTime,
        out GpuVideoFrame? preview) => PullVideo(frameIndex, fallback, presentationTime, true, out preview);

    private bool PullVideo(long frameIndex, Span<byte> destination, TimeSpan presentationTime,
        bool preferNative, out GpuVideoFrame? preview)
    {
        preview = null;
        ArgumentOutOfRangeException.ThrowIfNegative(frameIndex);
        ScreenObject[] inputs;
        object? generation;
        lock (inputsGate)
        {
            generation = run;
            inputs = videoSnapshot;
        }
        if (generation is null)
            return false;
        if (destination.Length != VideoFrameBytes)
            throw new ArgumentException("The destination must hold one NV12 frame.", nameof(destination));

        VideoLayer[] layers = ArrayPool<VideoLayer>.Shared.Rent(inputs.Length);
        try
        {
            int count = 0;
            foreach (var input in inputs)
            {
                if (Screen.TryResolveVideo(input, frameIndex, out var layer))
                    layers[count++] = layer;
            }

            var scene = layers.AsSpan(0, count);
            // Validate before dropping covered inputs for both native composition and packed fallback.
            // An explicitly supplied NV12 compositor must still receive the original multi-layer scene.
            if (preferNative && count > 1 &&
                (useDefaultCompositor || videoCompositor is VideoCompositor { IsHlg: false, Mode: VideoCompositorMode.Auto }))
            {
                int background = Nv12Compositor.ValidateAndFindBackground(Width, Height, scene, destination, hlg: false);
                if (background > 0) scene = scene[background..];
            }
            if (preferNative && TryNativePreview(scene) is { } image)
            {
                try
                {
                    if (!ReferenceEquals(Volatile.Read(ref run), generation)) return false;
                    DeliverGpuVideo(image, presentationTime, destination, frameIndex,
                        count > 1 && scene.Length == 1 ? scene : default);
                    preview = image;
                    return true;
                }
                finally { if (preview == null) image.Dispose(); }
            }
            MixVideo(scene, destination);
            if (!ReferenceEquals(Volatile.Read(ref run), generation))
                return false;
            DeliverVideo(destination, presentationTime, frameIndex);
            return true;
        }
        finally { ArrayPool<VideoLayer>.Shared.Return(layers, clearArray: true); }
    }

    /// <summary>Pulls registered PCM inputs, mixes them to stereo, and delivers the block to registered outputs.</summary>
    /// <returns>False when stopped or when the delivery check observes a different run. In-flight rendering can still update stereo.</returns>
    public bool TryMixAttachedAudio(long firstSample, Span<short> stereo, TimeSpan presentationTime, int sampleRate)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(firstSample);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        return TryMixAttachedAudio(firstSample, stereo, presentationTime, sampleRate, ValidateStereoDelivery(sampleRate));
    }

    /// <summary>Pulls, mixes, and delivers PCM16 using the configured <see cref="AudioFormat"/>.</summary>
    /// <remarks>Sample positions and block lengths are per channel at the configured sample rate.
    /// Tracks attached with <see cref="AttachAudioAtSampleRate"/> are pulled on their own sample timelines.</remarks>
    /// <returns>False when stopped or when the delivery check observes a different run. An in-flight render can still update destination.</returns>
    public bool TryMixAttachedAudio(long firstSample, Span<short> destination, TimeSpan presentationTime)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(firstSample);
        MixerAudioFormat format = RequireAudioFormat();
        return TryMixAttachedAudio(firstSample, destination, presentationTime, format.SampleRate, format);
    }

    private bool TryMixAttachedAudio(long firstSample, Span<short> destination, TimeSpan presentationTime,
        int sampleRate, MixerAudioFormat? format)
    {
        AudioInput[] inputs;
        AudioBus[] buses;
        object? generation;
        lock (inputsGate)
        {
            generation = run;
            inputs = audioSnapshot;
            buses = audioBuses;
        }
        if (generation is null)
            return false;
        int channels = format?.Channels ?? 2;
        if (destination.IsEmpty || destination.Length % channels != 0)
            throw new ArgumentException("The output must hold a non-empty block of complete PCM frames.",
                format is null ? "stereo" : nameof(destination));

        AudioTrack[] tracks = ArrayPool<AudioTrack>.Shared.Rent(inputs.Length);
        int[]? inputIds = null;
        short[][]? convertedBuffers = null;
        int convertedCount = 0;
        int frames = destination.Length / channels;
        try
        {
            if (buses.Length != 0) inputIds = ArrayPool<int>.Shared.Rent(inputs.Length);
            int count = 0;
            foreach (var input in inputs)
            {
                // A missing frame must not shift the IDs of the remaining tracks.
                if (inputIds != null) inputIds[count] = input.Track;
                if (input.Converter is not { } converter)
                {
                    if (Screen.TryResolveAudio(input.Item, firstSample, frames, out var track))
                        tracks[count++] = track;
                    continue;
                }

                var window = converter.GetWindow(firstSample, frames);
                if (!Screen.TryResolveAudio(input.Item, window.First, window.Frames, out var sourceTrack))
                    continue;
                if (sourceTrack.Channels < 1 || sourceTrack.Samples.Length != (long)window.Frames * sourceTrack.Channels)
                    throw new ArgumentException("A resampled track must provide a complete PCM block.");
                if (sourceTrack.Samples.Span.Overlaps(destination))
                    throw new ArgumentException("Input and output audio buffers must be separate.", nameof(destination));
                int length = checked(frames * sourceTrack.Channels);
                convertedBuffers ??= ArrayPool<short[]>.Shared.Rent(inputs.Length);
                short[] converted = ArrayPool<short>.Shared.Rent(length);
                convertedBuffers[convertedCount++] = converted;
                converter.Convert(sourceTrack.Samples.Span, sourceTrack.Channels, window.Center, window.Phase,
                    converted.AsSpan(0, length));
                tracks[count++] = sourceTrack with { Samples = converted.AsMemory(0, length) };
            }

            bool muted = IsAudioMuted;
            StereoAudioMixer.Mix(tracks.AsSpan(0, count), destination, muted, channels);
            if (!ReferenceEquals(Volatile.Read(ref run), generation))
                return false;
            DeliverAudio(destination, presentationTime, sampleRate, format, tracks.AsSpan(0, count), muted, buses, inputIds);
            return true;
        }
        finally
        {
            if (convertedBuffers is not null)
            {
                for (int i = 0; i < convertedCount; i++)
                    ArrayPool<short>.Shared.Return(convertedBuffers[i]);
                ArrayPool<short[]>.Shared.Return(convertedBuffers, clearArray: true);
            }
            if (inputIds != null) ArrayPool<int>.Shared.Return(inputIds);
            ArrayPool<AudioTrack>.Shared.Return(tracks, clearArray: true);
        }
    }
}
