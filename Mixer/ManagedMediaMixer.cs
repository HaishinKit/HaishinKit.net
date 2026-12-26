using HaishinKit.Mixer.Screens;
using HaishinKit.Mixer.Audio;
using HaishinKit.Mixer.Video;
using HaishinKit.Streaming;

namespace HaishinKit.Mixer;

/// <summary>Raw media delivered by a capture input, before mixing and encoding.</summary>
public sealed record InputCaptureStatistics(MediaTraffic Total, MediaTraffic Interval, TimeSpan IntervalDuration);

/// <summary>Optional statistics interface for an input's disposable capture handle.</summary>
public interface IInputCaptureStatisticsSource
{
    InputCaptureStatistics GetCaptureStatistics(bool resetInterval = false);
}

// Only live, buffered sources need to drop queued samples when they become audible.
internal interface IBufferedAudioInput
{
    void DiscardBufferedAudio();
}

/// <summary>The capture snapshot for one managed mixer track.</summary>
public sealed record MixerTrackCaptureStatistics(int Track, bool IsVideo, InputCaptureStatistics Statistics);

/// <summary>Owns the lifecycle of input handles registered with a media mixer.</summary>
/// <remarks>Serialize configuration, start, stop, and render calls on the capture owner thread.
/// Supply timing through <see cref="MediaMixer"/>. Use this wrapper to configure input tracks.
/// If opening an input and rolling it back both fail, an <see cref="AggregateException"/>
/// reports the opening error first and the cleanup error second.</remarks>
public sealed class ManagedMediaMixer : IDisposable
{
    private readonly Dictionary<(bool Video, int Track), Input> inputs = [];
    private bool disposed;

    public ManagedMediaMixer(int width, int height, IVideoCompositor? compositor = null) =>
        Mixer = new MediaMixer(width, height, compositor);

    /// <summary>Creates a managed mixer with a fixed format for configured audio renders.</summary>
    public ManagedMediaMixer(int width, int height, IVideoCompositor? compositor, MixerAudioFormat audioFormat) =>
        Mixer = new MediaMixer(width, height, compositor, audioFormat);

    public MediaMixer Mixer { get; }
    public bool IsRunning => Mixer.IsRunning;

    /// <summary>Registers an opener for an audio source, or removes the track when null.</summary>
    public void AttachAudio(int track, Func<(ScreenAudioSource Source, IDisposable Lifetime)>? open,
        float gain = 1, bool muted = false, int? leftChannel = null, int? rightChannel = null) =>
        AttachAudio(track, open, null, gain, muted, leftChannel, rightChannel);

    /// <summary>Registers an opener for a rate-aware PCM16 source on a fixed-format mixer.</summary>
    /// <remarks>The source follows the overlapping-window pull contract of
    /// <see cref="MediaMixer.AttachAudioAtSampleRate"/>. Passing a null opener detaches the track.</remarks>
    public void AttachAudioAtSampleRate(int track, int sourceSampleRate,
        Func<(ScreenAudioSource Source, IDisposable Lifetime)>? open, float gain = 1, bool muted = false,
        int? leftChannel = null, int? rightChannel = null) =>
        AttachAudio(track, open, open is null ? null : Mixer.CreateAudioConverter(sourceSampleRate),
            gain, muted, leftChannel, rightChannel);

    private void AttachAudio(int track, Func<(ScreenAudioSource Source, IDisposable Lifetime)>? open,
        Pcm16RateConverter? converter, float gain, bool muted, int? leftChannel, int? rightChannel)
    {
        if (open is not null && (!float.IsFinite(gain) || gain < 0))
            throw new ArgumentOutOfRangeException(nameof(gain));
        var mix = new AudioMix { Gain = gain, Muted = muted };
        SetInput(false, track, open is null ? null :
            new Input(() => Open(open, source => Mixer.AttachAudio(track, (first, count) =>
            {
                var frame = source(first, count);
                return mix.Muted || mix.Gain == 0 ? null : frame;
            }, converter, mix.EffectiveGain, muted: false, leftChannel, rightChannel)),
                () => Mixer.AttachAudio(track, null)) { Mix = mix });
    }

    /// <summary>Changes a managed track's mix and preserves it across stop and restart.</summary>
    public bool TrySetAudioTrackMix(int track, float gain = 1, bool muted = false)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegative(track);
        if (!float.IsFinite(gain) || gain < 0)
            throw new ArgumentOutOfRangeException(nameof(gain));

        if (!inputs.TryGetValue((false, track), out var input) || input.Mix is not { } mix)
            return false;

        if ((mix.Muted || mix.Gain == 0) && !muted && gain > 0)
            input.BufferedAudio?.DiscardBufferedAudio();
        mix.Gain = gain;
        mix.Muted = muted;
        if (IsRunning)
            Mixer.TrySetAudioTrackMix(track, mix.EffectiveGain);
        return true;
    }

    /// <summary>Registers an opener for a video source, or removes the track when null.</summary>
    public void AttachVideo(int track, Func<(ScreenVideoSource Source, IDisposable Lifetime)>? open,
        ScreenPlacement? placement = null, int zIndex = 0, byte opacity = 255)
    {
        SetInput(true, track, open is null ? null :
            new Input(() => Open(open, source => Mixer.AttachVideo(track, source, placement, zIndex, opacity)),
                () => Mixer.AttachVideo(track, null)));
    }

    /// <summary>Replaces or detaches several managed video tracks with default placement.</summary>
    /// <remarks>During a run, all new handles must open before the old tracks are replaced.
    /// If an opener fails, existing tracks remain active. A device that only supports one open
    /// handle must be detached before it can be opened again.</remarks>
    public void AttachVideos(IReadOnlyDictionary<int, Func<(ScreenVideoSource Source, IDisposable Lifetime)>?> openers)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(openers);
        var entries = openers.ToArray();
        foreach (var (track, _) in entries)
            ArgumentOutOfRangeException.ThrowIfNegative(track);

        var replacements = new Dictionary<int, Input?>();
        var sources = new Dictionary<int, ScreenVideoSource?>();
        bool running = IsRunning;
        try
        {
            foreach (var (track, open) in entries)
            {
                var input = open is null ? null : new Input(
                    () => Open(open, source => Mixer.AttachVideo(track, source)),
                    () => Mixer.AttachVideo(track, null));
                replacements.Add(track, input);
                if (running)
                {
                    ScreenVideoSource? source = null;
                    if (input is not null)
                        input.Adopt(Open(open!, found => source = found));
                    sources.Add(track, source);
                }
            }
            if (running)
                Mixer.AttachVideos(sources);
        }
        catch (Exception startupFailure)
        {
            Rollback(startupFailure, () => CloseReplaced(replacements.Values));
            throw;
        }

        var previous = new List<Input>();
        foreach (var (track, input) in replacements)
        {
            if (inputs.Remove((true, track), out Input? old))
                previous.Add(old);
            if (input is not null)
                inputs.Add((true, track), input);
        }
        CloseReplaced(previous);
    }

    private static void CloseReplaced(IEnumerable<Input?> replaced)
    {
        List<Exception>? failures = null;
        foreach (Input? input in replaced.Reverse())
        {
            try { input?.Close(); }
            catch (Exception error) { (failures ??= []).Add(error); }
        }
        if (failures is not null)
            throw new AggregateException(failures);
    }

    /// <summary>Opens registered inputs and allows the caller's render loop to pull them.</summary>
    public void StartRunning()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (IsRunning)
            return;

        try
        {
            foreach (var input in inputs.Values)
                input.Start();
            Mixer.StartRunning();
        }
        catch (Exception startupFailure)
        {
            Rollback(startupFailure, StopRunning);
            throw;
        }
    }

    /// <summary>Stops input pulls and releases handles. Registrations remain available for restart.</summary>
    public void StopRunning()
    {
        Mixer.StopRunning();
        List<Exception>? failures = null;
        foreach (Input input in inputs.Values.Reverse())
        {
            try { input.Stop(); }
            catch (Exception error) { (failures ??= []).Add(error); }
        }
        if (failures is not null)
            throw new AggregateException(failures);
    }

    /// <summary>Samples active inputs whose capture handles provide statistics.</summary>
    public IReadOnlyList<MixerTrackCaptureStatistics> GetCaptureStatistics(bool resetInterval = false)
    {
        var snapshots = new List<MixerTrackCaptureStatistics>();
        foreach (var (key, input) in inputs)
        {
            if (input.StatisticsSource is { } source)
                snapshots.Add(new(key.Track, key.Video, source.GetCaptureStatistics(resetInterval)));
        }
        return snapshots;
    }

    /// <summary>Closes input handles and clears this mixer's registrations.</summary>
    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        try { StopRunning(); }
        finally
        {
            inputs.Clear();
            Mixer.ClearOutputs();
        }
    }

    private void SetInput(bool video, int track, Input? replacement)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegative(track);
        var key = (video, track);
        inputs.TryGetValue(key, out Input? previous);
        if (replacement is null)
        {
            inputs.Remove(key);
            previous?.Stop();
            return;
        }

        if (IsRunning)
            replacement.Start();
        inputs[key] = replacement;
        // The replacement already owns this registration, so close the previous handle without detaching.
        previous?.Close();
    }

    private static IDisposable Open<T>(Func<(T Source, IDisposable Lifetime)> open, Action<T> register) where T : class
    {
        var (source, lifetime) = open();
        ArgumentNullException.ThrowIfNull(lifetime);
        try
        {
            ArgumentNullException.ThrowIfNull(source);
            register(source);
            return lifetime;
        }
        catch (Exception startupFailure)
        {
            Rollback(startupFailure, lifetime.Dispose);
            throw;
        }
    }

    // The caller rethrows the original exception with its stack when cleanup succeeds.
    internal static void Rollback(Exception startupFailure, Action cleanup)
    {
        try { cleanup(); }
        catch (Exception cleanupFailure) { throw new AggregateException(startupFailure, cleanupFailure); }
    }

    private sealed class AudioMix
    {
        public float Gain { get; set; }
        public bool Muted { get; set; }
        public float EffectiveGain => Gain == 0 ? 1 : Gain;
    }

    private sealed class Input(Func<IDisposable> open, Action detach)
    {
        private IDisposable? lifetime;
        public AudioMix? Mix { get; init; }
        public IBufferedAudioInput? BufferedAudio => lifetime as IBufferedAudioInput;
        public IInputCaptureStatisticsSource? StatisticsSource => lifetime as IInputCaptureStatisticsSource;

        public void Start() => Adopt(open());
        public void Adopt(IDisposable handle)
        {
            lifetime = handle;
        }

        public void Stop()
        {
            if (lifetime is null)
                return;
            try { detach(); }
            finally { Close(); }
        }

        public void Close()
        {
            var handle = lifetime;
            lifetime = null;
            handle?.Dispose();
        }
    }
}
