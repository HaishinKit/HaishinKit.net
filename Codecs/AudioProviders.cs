using HaishinKit.Streaming;

namespace HaishinKit.Codecs;

// Unlike packet-only decoder factories, AAC decoders need the incoming AudioSpecificConfig.
internal interface IAudioCodecProvider : IAudioEncoderFactory
{
    bool IsDecoderAvailable { get; }
    IAudioDecoder CreateDecoder(ReadOnlySpan<byte> configuration);
}

public sealed partial class AudioCodecRegistry
{
    internal const string OpusIdentifier = "libopus";
    internal const string FdkAacIdentifier = "fdk-aac";

    // One immutable snapshot for all registries. Explicit application registrations still win.
    private static readonly object providerGate = new();
    private static volatile Providers providers = new(null, null);
    internal static IReadOnlyList<AacEncoderOptions> AacEncoders => providers.AacEncoders;
    internal static bool IsOpusDecoderAvailable => providers.Opus?.IsDecoderAvailable == true;
    internal static bool IsFdkAacDecoderAvailable => providers.FdkAac?.IsDecoderAvailable == true;

    internal static IAudioDecoder CreateFdkAacDecoder(ReadOnlySpan<byte> configuration)
    {
        var provider = providers.FdkAac ?? throw new NotSupportedException(
            "AAC decoding at this rate requires HaishinKit.Codecs.FdkAac (FdkAacCodec.Register()).");
        return provider.CreateDecoder(configuration);
    }

    internal static void Install(IAudioCodecProvider provider)
    {
        lock (providerGate)
        {
            var current = providers;
            if (provider.Identifier == OpusIdentifier && current.Opus is null)
                providers = new(provider, current.FdkAac);
            else if (provider.Identifier == FdkAacIdentifier && current.FdkAac is null)
                providers = new(current.Opus, provider);
        }
    }

    private sealed class Providers
    {
        internal IAudioCodecProvider? Opus { get; }
        internal IAudioCodecProvider? FdkAac { get; }
        internal IReadOnlyList<(string Identifier, IAudioEncoderFactory Factory)> Encoders { get; }
        internal IReadOnlyList<AacEncoderOptions> AacEncoders { get; }

        internal Providers(IAudioCodecProvider? opus, IAudioCodecProvider? fdkAac)
        {
            Opus = opus;
            FdkAac = fdkAac;
            var routes = new List<AacEncoderOptions>();
            var factories = new List<(string, IAudioEncoderFactory)>();
            if (opus != null) factories.Add((opus.Identifier, opus));
#if WINDOWS
            if (OperatingSystem.IsWindows())
                AddAac(new MediaFoundation.MediaFoundationAacEncoderFactory(), "Media Foundation", CodecProviderMode.Software);
#else
            if (OperatingSystem.IsMacOS())
                AddAac(new Aac.AVAudioConverterEncoderFactory(), "AVAudioConverter", CodecProviderMode.Auto);
#endif
            if (fdkAac != null)
                AddAac(fdkAac, "FDK-AAC", CodecProviderMode.Software, !OperatingSystem.IsLinux());
            Encoders = factories.AsReadOnly();
            AacEncoders = routes.AsReadOnly();

            void AddAac(IAudioEncoderFactory factory, string name, CodecProviderMode mode, bool fallback = false)
            {
                factories.Add((factory.Identifier, factory));
                routes.Add(new(factory, name, mode, fallback));
            }
        }
    }
}
