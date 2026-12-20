using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HaishinKit.Mixer.Screens.Scene;

/// <summary>A declaration for one use of an asset. Missing declarations are unknown.</summary>
public enum SceneAssetPermission { Unknown, Allowed, Denied, Conditional }

public sealed record SceneAssetPermissions
{
    private SceneAssetPermission? liveStreaming, monetizedStreaming, archive, templateRedistribution, appBundling;

    public SceneAssetPermissions(
        SceneAssetPermission? LiveStreaming = null,
        SceneAssetPermission? MonetizedStreaming = null,
        SceneAssetPermission? Archive = null,
        SceneAssetPermission? TemplateRedistribution = null,
        SceneAssetPermission? AppBundling = null)
    {
        liveStreaming = LiveStreaming;
        monetizedStreaming = MonetizedStreaming;
        archive = Archive;
        templateRedistribution = TemplateRedistribution;
        appBundling = AppBundling;
    }

    public SceneAssetPermission LiveStreaming { get => liveStreaming.GetValueOrDefault(); init => liveStreaming = value; }
    public SceneAssetPermission MonetizedStreaming { get => monetizedStreaming.GetValueOrDefault(); init => monetizedStreaming = value; }
    public SceneAssetPermission Archive { get => archive.GetValueOrDefault(); init => archive = value; }
    public SceneAssetPermission TemplateRedistribution { get => templateRedistribution.GetValueOrDefault(); init => templateRedistribution = value; }
    public SceneAssetPermission AppBundling { get => appBundling.GetValueOrDefault(); init => appBundling = value; }

    internal sealed class Converter : JsonConverter<SceneAssetPermissions>
    {
        private sealed record Wire(SceneAssetPermission? LiveStreaming = null, SceneAssetPermission? MonetizedStreaming = null,
            SceneAssetPermission? Archive = null, SceneAssetPermission? TemplateRedistribution = null,
            SceneAssetPermission? AppBundling = null);

        public override SceneAssetPermissions Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            var wire = JsonSerializer.Deserialize<Wire>(ref reader, options) ?? throw new JsonException("Missing permissions.");
            return new(wire.LiveStreaming, wire.MonetizedStreaming, wire.Archive, wire.TemplateRedistribution, wire.AppBundling);
        }

        public override void Write(Utf8JsonWriter writer, SceneAssetPermissions value, JsonSerializerOptions options) =>
            JsonSerializer.Serialize(writer, new Wire(value.liveStreaming, value.monetizedStreaming, value.archive,
                value.templateRedistribution, value.appBundling), options);
    }
}

public sealed record SceneAssetLicense(string? SpdxId = null, string? Url = null, string? Terms = null);

/// <summary>Asset rights declarations and public attribution. Do not put private evidence in these fields.</summary>
public sealed record SceneAssetRights(string Id, string? MediaPath = null, string? Title = null,
    IReadOnlyList<string>? Creators = null, IReadOnlyList<string>? RightsHolders = null,
    string? SourceUrl = null, SceneAssetLicense? License = null, string? Credit = null,
    string? Modifications = null, SceneAssetPermissions? Permissions = null);

/// <summary>Attribution and licensing for the composition itself.</summary>
public sealed record SceneCompositionRights(string? Title = null, IReadOnlyList<string>? Creators = null,
    IReadOnlyList<string>? RightsHolders = null, string? SourceUrl = null, SceneAssetLicense? License = null,
    string? Credit = null, string? Modifications = null);

/// <summary>The authoritative rights ledger for a scene.</summary>
[JsonConverter(typeof(SceneRights.LedgerConverter))]
public sealed record SceneRights(IReadOnlyList<SceneAssetRights> Assets)
{
    public SceneCompositionRights? Scene { get; init; }
    public const int MaximumAssetCount = 256;

    internal static SceneRights Empty { get; } = new(Array.Empty<SceneAssetRights>());

    private static readonly JsonSerializerOptions WireOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false,
        MaxDepth = 32,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new PermissionConverter(), new SceneAssetPermissions.Converter() }
    };

    internal static SceneRights Decode(byte[] json)
    {
        try
        {
            return JsonSerializer.Deserialize<SceneRights>(json, WireOptions) ??
                throw new InvalidDataException("The scene rights ledger is empty.");
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("The scene rights ledger has invalid or unrecognized data.", error);
        }
    }

    internal byte[] Encode() => JsonSerializer.SerializeToUtf8Bytes(this, WireOptions);

    private sealed record WireLedger(IReadOnlyList<SceneAssetRights> Assets, SceneCompositionRights? Scene = null);

    internal sealed class LedgerConverter : JsonConverter<SceneRights>
    {
        public LedgerConverter() { }
        public override bool HandleNull => true;

        public override SceneRights Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            var value = JsonSerializer.Deserialize<WireLedger>(ref reader, WireOptions) ??
                throw new JsonException("Missing scene rights ledger.");
            try { return new SceneRights(value.Assets) { Scene = value.Scene }.Validate(); }
            catch (InvalidDataException error) { throw new JsonException(error.Message, error); }
        }

        public override void Write(Utf8JsonWriter writer, SceneRights value, JsonSerializerOptions options)
        {
            if (value is null)
                throw new JsonException("Missing scene rights ledger.");
            var checkedValue = value.Validate();
            JsonSerializer.Serialize(writer, new WireLedger(checkedValue.Assets, checkedValue.Scene), WireOptions);
        }
    }

    internal SceneRights Validate(IReadOnlyDictionary<string, byte[]>? resources = null)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        if (Assets is null)
            throw new InvalidDataException("The scene rights ledger is missing assets.");

        if (Assets.Count > MaximumAssetCount)
            throw new InvalidDataException("The scene rights ledger has too many assets.");

        var copied = new List<SceneAssetRights>();
        foreach (var asset in Assets)
        {
            if (asset is null || string.IsNullOrWhiteSpace(asset.Id) || !ids.Add(asset.Id))
                throw new InvalidDataException("Scene asset identifiers must be nonempty and unique.");
            if (asset.MediaPath is { } path && (!path.StartsWith("media/", StringComparison.Ordinal) ||
                !SceneFile.IsResourceName(path[6..]) || resources is not null && !resources.ContainsKey(path[6..])))
                throw new InvalidDataException("Scene asset media paths must refer to bundled resources.");
            if (asset.Permissions is { } p && (!Enum.IsDefined(p.LiveStreaming) ||
                !Enum.IsDefined(p.MonetizedStreaming) || !Enum.IsDefined(p.Archive) ||
                !Enum.IsDefined(p.TemplateRedistribution) || !Enum.IsDefined(p.AppBundling)))
                throw new InvalidDataException("The scene rights ledger has an unknown permission value.");

            ValidateText(asset.Id, asset.MediaPath, asset.Title, asset.SourceUrl,
                asset.License?.SpdxId, asset.License?.Url, asset.License?.Terms, asset.Credit, asset.Modifications);
            copied.Add(asset with { Creators = CopyNames(asset.Creators), RightsHolders = CopyNames(asset.RightsHolders) });
        }
        SceneCompositionRights? composition = Scene;
        if (composition is not null)
        {
            ValidateText(composition.Title, composition.SourceUrl, composition.License?.SpdxId, composition.License?.Url,
                composition.License?.Terms, composition.Credit, composition.Modifications);
            composition = composition with { Creators = CopyNames(composition.Creators), RightsHolders = CopyNames(composition.RightsHolders) };
        }
        return new(copied.AsReadOnly()) { Scene = composition };

        static IReadOnlyList<string>? CopyNames(IReadOnlyList<string>? names)
        {
            if (names is null)
                return null;
            var copy = names.ToArray();
            if (Array.Exists(copy, static name => name is null))
                throw new InvalidDataException("The scene rights ledger has a null attribution name.");
            ValidateText(copy);
            return Array.AsReadOnly(copy);
        }
    }

    /// <summary>Generates UTF-8-compatible plain text attribution from the public ledger fields.</summary>
    public string FormatCredits()
    {
        var credits = new StringBuilder();
        if (Scene is { } composition)
            Append(composition.Title ?? "Scene", composition.Creators, composition.RightsHolders,
                composition.SourceUrl, composition.License, composition.Credit, composition.Modifications);
        foreach (var asset in Assets)
            Append(asset.Title ?? asset.Id, asset.Creators, asset.RightsHolders, asset.SourceUrl,
                asset.License, asset.Credit, asset.Modifications);
        return credits.ToString();

        void Append(string title, IReadOnlyList<string>? creators, IReadOnlyList<string>? holders,
            string? source, SceneAssetLicense? license, string? credit, string? modifications)
        {
            if (credits.Length != 0)
                credits.Append('\n');
            credits.Append(title).Append('\n');
            Add("Creators", creators is { Count: > 0 } ? string.Join(", ", creators) : null);
            Add("Rights holders", holders is { Count: > 0 } ? string.Join(", ", holders) : null);
            Add("Source", source);
            Add("License", license?.SpdxId);
            Add("License URL", license?.Url);
            Add("Terms", license?.Terms);
            Add("Credit", credit);
            Add("Modifications", modifications);
        }

        void Add(string label, string? text)
        {
            if (!string.IsNullOrEmpty(text))
                credits.Append(label).Append(": ").Append(text).Append('\n');
        }
    }
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static void ValidateText(params string?[] values)
    {
        try
        {
            foreach (var value in values)
                if (value is not null)
                    _ = StrictUtf8.GetByteCount(value);
        }
        catch (EncoderFallbackException error)
        {
            throw new InvalidDataException("The scene contains malformed Unicode.", error);
        }
    }

    private sealed class PermissionConverter : JsonConverter<SceneAssetPermission>
    {
        public override SceneAssetPermission Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.Null)
                return SceneAssetPermission.Unknown;
            if (reader.TokenType == JsonTokenType.String)
            {
                if (reader.ValueTextEquals("unknown"u8)) return SceneAssetPermission.Unknown;
                if (reader.ValueTextEquals("allowed"u8)) return SceneAssetPermission.Allowed;
                if (reader.ValueTextEquals("denied"u8)) return SceneAssetPermission.Denied;
                if (reader.ValueTextEquals("conditional"u8)) return SceneAssetPermission.Conditional;
            }
            throw new JsonException("Unknown scene asset permission.");
        }

        public override void Write(Utf8JsonWriter writer, SceneAssetPermission value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value switch
            {
                SceneAssetPermission.Unknown => "unknown",
                SceneAssetPermission.Allowed => "allowed",
                SceneAssetPermission.Denied => "denied",
                SceneAssetPermission.Conditional => "conditional",
                _ => throw new JsonException("Unknown scene asset permission.")
            });
    }
}
