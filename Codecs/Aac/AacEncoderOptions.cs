using HaishinKit.Streaming;

namespace HaishinKit.Codecs;

/// <summary>Built-in AAC-LC encoder route. Static eligibility does not require a native library.</summary>
public sealed class AacEncoderOptions
{
    readonly IAudioEncoderFactory factory;
    internal AacEncoderOptions(IAudioEncoderFactory factory, string provider, CodecProviderMode mode, bool fallback)
    {
        this.factory = factory;
        Provider = provider;
        Mode = mode;
        IsFallback = fallback;
        // All built-ins accept a 96 kbps stereo request at the factory selection stage.
        SampleRates = Array.AsReadOnly(AudioCodec.AacSampleRates.Where(rate => Supports(new(rate, 2, 96_000))).ToArray());
    }

    public string FactoryIdentifier => factory.Identifier;
    public string Provider { get; }
    public CodecProviderMode Mode { get; }
    /// <summary>Optional encoder for rates outside the platform's primary route.
    /// The registry never retries failed encoder initialization on a different backend.</summary>
    public bool IsFallback { get; }
    public IReadOnlyList<int> SampleRates { get; }
    public IReadOnlyList<int> ChannelCounts { get; } = Array.AsReadOnly<int>([1, 2]);

    /// <summary>Checks registry selection rules, including fixed Media Foundation bitrate restrictions.
    /// AVAudioConverter and FDK-AAC validate bitrate at initialization. Use ProbeBitrates for those checks.</summary>
    public bool Supports(AudioEncoderSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return settings.Bitrate > 0 && factory.IsAvailable(AudioStreamCodec.AacRaw, settings);
    }

    /// <summary>Opens this specific built-in encoder once per distinct target bitrate in bits per second.
    /// Run on a worker thread (MTA on Windows). Success reflects initialization, not measured output.</summary>
    public IReadOnlyDictionary<int, CodecProbeResult> ProbeBitrates(int sampleRate, int channels, IEnumerable<int> bitrates)
    {
        ArgumentNullException.ThrowIfNull(bitrates);
        return bitrates.Distinct().ToDictionary(bitrate => bitrate, bitrate => CodecCapabilities.Probe(() =>
        {
            using var encoder = AudioCodecRegistry.Shared.CreateEncoder(AudioStreamCodec.AacRaw,
                new(sampleRate, channels, bitrate), FactoryIdentifier);
        }));
    }
}

public static partial class CodecCapabilities
{
    /// <summary>Built-in AAC-LC routes, including optional libraries. Application registrations take precedence.</summary>
    public static IReadOnlyList<AacEncoderOptions> AacEncoders => AudioCodecRegistry.AacEncoders;

    /// <summary>Built-in route for an indexed sample rate in Hz. Null if no encoder handles this rate.</summary>
    public static AacEncoderOptions? GetAacEncoderOptions(int sampleRate) =>
        AacEncoders.FirstOrDefault(route => route.SampleRates.Contains(sampleRate));
}
