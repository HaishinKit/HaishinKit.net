using HaishinKit.Streaming;

namespace HaishinKit.Codecs;

/// <summary>PCM format and target bitrate for an audio encoder.</summary>
public sealed record AudioEncoderSettings(int SampleRate = 48_000, int Channels = 2, int Bitrate = 128_000);

/// <summary>Encodes fixed-size interleaved PCM16 blocks on one processing thread.</summary>
public interface IAudioEncoder : IDisposable
{
    /// <summary>Number of PCM samples per channel accepted by each Encode call.</summary>
    int SamplesPerFrame { get; }

    /// <summary>Encoder delay in samples per channel. Append silence to flush delayed audio.</summary>
    int Lookahead { get; }

    AudioStreamFormat GetStreamFormat();

    /// <summary>Returns an independently owned compressed packet for the block.</summary>
    byte[] Encode(ReadOnlySpan<short> pcm);
}

/// <summary>Describes and creates independent audio encoders. Factories must be safe to share.</summary>
public interface IAudioEncoderFactory
{
    string Identifier { get; }
    IReadOnlyCollection<AudioStreamCodec> Codecs { get; }
    bool IsAvailable(AudioStreamCodec codec, AudioEncoderSettings settings);
    IAudioEncoder Create(AudioStreamCodec codec, AudioEncoderSettings settings);
}

public sealed partial class AudioCodecRegistry
{
    private readonly EncoderFactories<AudioStreamCodec, AudioEncoderSettings, IAudioEncoderFactory, IAudioEncoder> encoders = new();
    // Reserve optional package identifiers even when an application registers a custom factory first.
    private static readonly HashSet<string> BuiltInEncoderIdentifiers = new(StringComparer.Ordinal)
    {
        OpusIdentifier, FdkAacIdentifier,
#if WINDOWS
        "media-foundation-aac"
#else
        Aac.AVAudioConverterEncoderFactory.Id
#endif
    };

    /// <summary>Registers an encoder factory. The first eligible registration wins.</summary>
    public void RegisterEncoder(IAudioEncoderFactory factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        encoders.Register(factory, factory.Identifier, factory.Codecs, BuiltInEncoderIdentifiers);
    }

    /// <summary>Creates an encoder. With an identifier, only that factory is considered.</summary>
    public IAudioEncoder CreateEncoder(AudioStreamCodec codec, AudioEncoderSettings settings, string? factoryIdentifier = null) =>
        CreateEncoder(codec, settings, factoryIdentifier, out _);

    internal IAudioEncoder CreateEncoder(AudioStreamCodec codec, AudioEncoderSettings settings, string? factoryIdentifier,
        out string? registration)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(settings.SampleRate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(settings.Channels);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(settings.Bitrate);
        return encoders.Create(codec, settings, factoryIdentifier, static (f, c, s) => f.IsAvailable(c, s),
            static (f, c, s) => f.Create(c, s), providers.Encoders, out registration);
    }
}
