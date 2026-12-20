using System.Collections.Frozen;
using HaishinKit.Streaming;

namespace HaishinKit.Codecs;

/// <summary>An audio decoder owned by one processing thread.</summary>
public interface IAudioDecoder : IDisposable
{
    int SampleRate { get; }
    int PlaybackChannels { get; }

    /// <summary>Returns caller-owned interleaved PCM16, or null when no samples were decoded.</summary>
    /// <remarks>Coded PCM may alias the returned array. It is valid until the next Decode, Reset or Dispose.</remarks>
    short[]? Decode(ReadOnlySpan<byte> packet, out ReadOnlySpan<short> codedPcm, out int codedChannels);

    /// <summary>Discards decoder history after a discontinuity.</summary>
    void Reset();
}

// Use only on sessions that never request coded-channel PCM.
internal interface IPlaybackOnlyAudioDecoder
{
    short[]? DecodePlaybackOnly(ReadOnlySpan<byte> packet);
}

/// <summary>Describes and creates independent audio decoders. Factories must be safe to share.</summary>
public interface IAudioDecoderFactory
{
    string Identifier { get; }
    IReadOnlyCollection<AudioStreamCodec> Codecs { get; }

    /// <summary>Reports eligibility in the current environment. Native setup can still fail.</summary>
    bool IsAvailable(AudioStreamCodec codec);
    IAudioDecoder Create(AudioStreamCodec codec);
}

/// <summary>Immutable metadata captured when an audio decoder factory is registered.</summary>
public sealed record AudioDecoderFactoryInfo(string Identifier, IReadOnlySet<AudioStreamCodec> Codecs);

/// <summary>Selects audio encoder and decoder factories independently from transport format support.</summary>
public sealed partial class AudioCodecRegistry
{
    private sealed record Entry(AudioDecoderFactoryInfo Info, IAudioDecoderFactory Factory);
    private readonly object gate = new();
    private Entry[] entries = [];

    /// <summary>The registry used by audio playback unless an application supplies another registry.</summary>
    public static AudioCodecRegistry Shared { get; } = new();

    /// <summary>Explicit decoder registrations in priority order.</summary>
    public IReadOnlyList<AudioDecoderFactoryInfo> Factories =>
        Volatile.Read(ref entries).Select(entry => entry.Info).ToArray();

    /// <summary>Returns the distinct codecs declared by built-in and registered audio factories in enum order.</summary>
    /// <remarks>This snapshot does not initialize native codecs or guarantee that a session can be created.</remarks>
    public IReadOnlyList<AudioStreamCodec> GetCodecs()
    {
        // Both registries publish immutable entries. Capture them together before enumerating.
        IEnumerable<AudioStreamCodec> registered;
        lock (gate)
            registered = encoders.RegisteredCodecs.Concat(entries.SelectMany(entry => entry.Info.Codecs));

        return providers.Encoders.SelectMany(entry => entry.Factory.Codecs)
            .Concat(registered)
            .Distinct().Order().ToList().AsReadOnly();
    }

    /// <summary>Registers a factory for subsequent decoder creation. First available registration wins.</summary>
    public void Register(IAudioDecoderFactory factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        string identifier = factory.Identifier;
        ArgumentException.ThrowIfNullOrWhiteSpace(identifier);
        var codecs = factory.Codecs.ToFrozenSet();
        if (codecs.Count == 0 || codecs.Any(codec => !Enum.IsDefined(codec)))
            throw new ArgumentException("An audio decoder factory must declare supported audio codecs.", nameof(factory));

        lock (gate)
        {
            if (identifier == OpusIdentifier || entries.Any(entry => entry.Info.Identifier == identifier))
                throw new ArgumentException($"Audio decoder factory '{identifier}' is already registered or reserved.", nameof(factory));
            Volatile.Write(ref entries, [.. entries, new(new(identifier, codecs), factory)]);
        }
    }

    internal bool HasRegisteredDecoder(AudioStreamCodec codec) =>
        Volatile.Read(ref entries).Any(entry => entry.Info.Codecs.Contains(codec) && entry.Factory.IsAvailable(codec));

    /// <summary>Creates an independent decoder using registration order and then the optional libopus fallback.</summary>
    /// <remarks>An explicit identifier selects that factory only. Setup errors from a selected factory propagate.</remarks>
    public IAudioDecoder CreateDecoder(AudioStreamCodec codec, string? factoryIdentifier = null) =>
        CreateDecoder(codec, factoryIdentifier, out _);

    internal IAudioDecoder CreateDecoder(AudioStreamCodec codec, string? factoryIdentifier, out string? registration)
    {
        foreach (var entry in Volatile.Read(ref entries))
        {
            if ((factoryIdentifier is null || entry.Info.Identifier == factoryIdentifier) && entry.Info.Codecs.Contains(codec))
            {
                registration = entry.Info.Identifier;
                if (entry.Factory.IsAvailable(codec)) return entry.Factory.Create(codec);
            }
        }
        registration = null;
        if ((factoryIdentifier is null || factoryIdentifier == OpusIdentifier) && codec == AudioStreamCodec.Opus)
        {
            var provider = providers.Opus ?? throw new NotSupportedException(
                "Opus playback requires an audio decoder registration or HaishinKit.Codecs.Opus (OpusCodec.Register()).");
            return provider.CreateDecoder(default);
        }

        throw new NotSupportedException(factoryIdentifier is null
            ? $"No available decoder for {codec}."
            : $"Audio decoder factory '{factoryIdentifier}' is unavailable for {codec}.");
    }
}
