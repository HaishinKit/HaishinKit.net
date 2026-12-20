using System.Collections.Frozen;

namespace HaishinKit.Codecs;

internal sealed class EncoderFactories<TCodec, TSettings, TFactory, TEncoder>
    where TCodec : struct, Enum
    where TFactory : class
{
    private sealed record Entry(string Identifier, IReadOnlySet<TCodec> Codecs, TFactory Factory);
    private readonly object gate = new();
    private Entry[] entries = [];

    public IEnumerable<TCodec> RegisteredCodecs =>
        Volatile.Read(ref entries).SelectMany(entry => entry.Codecs);

    internal TFactory? Find(string identifier) =>
        Volatile.Read(ref entries).FirstOrDefault(entry => entry.Identifier == identifier)?.Factory;

    public void Register(TFactory factory, string identifier, IReadOnlyCollection<TCodec> codecs, IReadOnlySet<string> builtInIdentifiers)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(identifier);
        var supported = codecs.ToFrozenSet();
        if (supported.Count == 0 || supported.Any(codec => !Enum.IsDefined(codec)))
            throw new ArgumentException("An encoder factory must declare supported codecs.", nameof(factory));

        lock (gate)
        {
            if (builtInIdentifiers.Contains(identifier) || entries.Any(entry => entry.Identifier == identifier))
                throw new ArgumentException($"Encoder factory '{identifier}' is already registered or reserved.", nameof(factory));
            Volatile.Write(ref entries, [.. entries, new(identifier, supported, factory)]);
        }
    }

    public TEncoder Create(TCodec codec, TSettings settings, string? identifier,
        Func<TFactory, TCodec, TSettings, bool> isAvailable, Func<TFactory, TCodec, TSettings, TEncoder> create,
        IReadOnlyList<(string Identifier, TFactory Factory)> builtIns, out string? registration)
    {
        // Capture the selected registration during the actual lookup. A second availability
        // check can return a different answer or acquire a hardware session twice.
        foreach (var entry in Volatile.Read(ref entries))
        {
            if ((identifier is null || identifier == entry.Identifier) && entry.Codecs.Contains(codec))
            {
                registration = entry.Identifier;
                if (isAvailable(entry.Factory, codec, settings))
                    return create(entry.Factory, codec, settings);
            }
        }
        registration = null;

        foreach (var (builtInIdentifier, factory) in builtIns)
        {
            if ((identifier is null || identifier == builtInIdentifier) && isAvailable(factory, codec, settings))
                return create(factory, codec, settings);
        }

        throw new NotSupportedException(identifier is null
            ? $"No available encoder for {codec}."
            : $"Encoder factory '{identifier}' is unavailable for {codec}.");
    }
}
