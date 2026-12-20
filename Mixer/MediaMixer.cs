using HaishinKit.Mixer.Screens;
using HaishinKit.Mixer.Audio;
using HaishinKit.Mixer.Video;
using HaishinKit.Mixer.Graphics;

namespace HaishinKit.Mixer;

/// <summary>Mixes timestamp-aligned input frames into a canvas and PCM16 audio.</summary>
/// <remarks>The caller supplies capture and timing. Timed mix methods deliver to registered outputs.</remarks>
public sealed partial class MediaMixer(int width, int height, IVideoCompositor? compositor = null)
{
    /// <summary>Logical video inputs shared by independently placed scene objects.</summary>
    public VideoTrackRegistry VideoTracks { get; } = new();

    /// <summary>Independent screens delivered to registered track outputs with each timed program frame.</summary>
    public VideoOutputTrackRegistry VideoOutputTracks { get; } = new(width, height);

    private readonly bool useDefaultCompositor = compositor is null;
    private readonly IVideoCompositor videoCompositor = compositor ?? new Nv12Compositor();
    private readonly MediaOutputRegistry<IMediaMixerOutput> outputs = new();
    private volatile bool isAudioMuted;

    public int Width { get; } = width;
    public int Height { get; } = height;
    public int VideoFrameBytes { get; } = Nv12Size.ByteCount(width, height);

    /// <summary>The format for the configured audio overloads, when supplied.</summary>
    public MixerAudioFormat? AudioFormat { get; }

    /// <summary>Creates a mixer with a fixed sample rate and channel count for configured audio renders.</summary>
    public MediaMixer(int width, int height, IVideoCompositor? compositor, MixerAudioFormat audioFormat)
        : this(width, height, compositor)
    {
        ArgumentNullException.ThrowIfNull(audioFormat);
        AudioFormat = audioFormat;
    }

    /// <summary>Silences mixed audio while preserving its sample count and delivery timestamps.</summary>
    /// <remarks>Defaults to false. Changes take effect on the next audio block.</remarks>
    public bool IsAudioMuted
    {
        get => isAudioMuted;
        set => isAudioMuted = value;
    }

    public void RegisterOutput(IMediaMixerOutput output)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (AudioFormat?.Channels == 1 && output is not IFormattedMediaMixerOutput)
            throw new ArgumentException("A mono mixer requires a formatted output.", nameof(output));
        outputs.Register(output);
    }

    /// <summary>Detaches an output. A delivery already in progress may still call it.</summary>
    public void UnregisterOutput(IMediaMixerOutput output) => outputs.Unregister(output);

    public void ClearOutputs() => outputs.Clear();

    /// <summary>Renders video layers in back-to-front order.</summary>
    public void MixVideo(ReadOnlySpan<VideoLayer> layers, Span<byte> destination)
    {
        if (destination.Length != VideoFrameBytes)
            throw new ArgumentException("The destination must hold one NV12 frame.", nameof(destination));
        videoCompositor.Compose(Width, Height, layers, destination);
    }

    /// <summary>Delivers a completed NV12 surface to registered outputs and then to the synchronous consumer.</summary>
    /// <remarks>With VideoCompositor, the GPU result can be read without copying it into fallback.
    /// Other compositors use the supplied packed NV12 array. Do not read fallback as the render result.</remarks>
    public void MixVideoSurface<T>(ReadOnlySpan<VideoLayer> layers, byte[] fallback, TimeSpan presentationTime,
        T state, Action<T, VideoSurface> consume)
    {
        ArgumentNullException.ThrowIfNull(consume);
        ArgumentNullException.ThrowIfNull(fallback);
        if (fallback.Length != VideoFrameBytes)
            throw new ArgumentException("Expected one NV12 frame.", nameof(fallback));
        if (videoCompositor is VideoCompositor { IsHlg: false } backend)
        {
            backend.ComposeSurface(Width, Height, layers, fallback, (mixer: this, presentationTime, state, consume),
                static (context, surface) =>
                {
                    context.mixer.DeliverVideo(surface.Pixels, context.presentationTime);
                    context.consume(context.state, surface);
                });
        }
        else
        {
            MixVideo(layers, fallback, presentationTime);
            consume(state, new VideoSurface(Width, Height, false, fallback, VideoSurfaceStorage.Cpu));
        }
    }

    /// <summary>Mixes PCM16 tracks at a common sample rate into interleaved stereo.</summary>
    public void MixAudio(ReadOnlySpan<AudioTrack> tracks, Span<short> stereo) =>
        StereoAudioMixer.Mix(tracks, stereo, IsAudioMuted);

    /// <summary>Renders and synchronously delivers a timestamped video frame to registered outputs.</summary>
    public void MixVideo(ReadOnlySpan<VideoLayer> layers, Span<byte> destination, TimeSpan presentationTime)
    {
        MixVideo(layers, destination);
        DeliverVideo(destination, presentationTime);
    }

    /// <summary>Mixes and synchronously delivers a timestamped stereo block to registered outputs.</summary>
    public void MixAudio(ReadOnlySpan<AudioTrack> tracks, Span<short> stereo, TimeSpan presentationTime, int sampleRate)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        MixerAudioFormat? format = ValidateStereoDelivery(sampleRate);
        bool muted = IsAudioMuted;
        StereoAudioMixer.Mix(tracks, stereo, muted);
        DeliverAudio(stereo, presentationTime, sampleRate, format, tracks, muted, audioBuses);
    }

    /// <summary>Mixes and delivers PCM16 in the configured <see cref="AudioFormat"/>.</summary>
    /// <remarks>Tracks must already use the configured sample rate.</remarks>
    public void MixAudio(ReadOnlySpan<AudioTrack> tracks, Span<short> destination, TimeSpan presentationTime)
    {
        MixerAudioFormat format = RequireAudioFormat();
        bool muted = IsAudioMuted;
        StereoAudioMixer.Mix(tracks, destination, muted, format.Channels);
        DeliverAudio(destination, presentationTime, format.SampleRate, format, tracks, muted, audioBuses);
    }

    private MixerAudioFormat RequireAudioFormat() => AudioFormat ??
        throw new InvalidOperationException("Configure a mixer audio format to use this overload.");

    private MixerAudioFormat? ValidateStereoDelivery(int sampleRate)
    {
        if (AudioFormat is { } format && (format.Channels != 2 || format.SampleRate != sampleRate))
            throw new InvalidOperationException("The stereo render does not match the configured audio format.");
        return AudioFormat;
    }

    private void DeliverVideo(ReadOnlySpan<byte> destination, TimeSpan presentationTime, long? frameIndex = null)
    {
        var receivers = outputs.Snapshot;
        foreach (var output in receivers)
            output.OnVideo(presentationTime, destination, Width, Height);
        VideoOutputTracks.Deliver(receivers, presentationTime, frameIndex);
    }

    private void DeliverAudio(ReadOnlySpan<short> samples, TimeSpan presentationTime, int sampleRate,
        MixerAudioFormat? format, ReadOnlySpan<AudioTrack> inputs, bool muted, AudioBus[] buses,
        ReadOnlySpan<int> inputIds = default)
    {
        var subscribers = outputs.Snapshot;
        foreach (var output in subscribers)
        {
            if (format is not null && output is IFormattedMediaMixerOutput formattedOutput)
                formattedOutput.OnAudio(presentationTime, samples, format);
            else
                output.OnAudio(presentationTime, samples, sampleRate);
        }
        if (buses.Length != 0)
            DeliverAudioBuses(subscribers, buses, inputs, inputIds, muted, samples.Length / (format?.Channels ?? 2),
                presentationTime, sampleRate, format);
    }
}
