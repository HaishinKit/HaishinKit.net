using System.Buffers;
using System.Buffers.Text;
using System.Collections.ObjectModel;
using System.IO.Compression;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace HaishinKit.Mixer.Screens.Scene;

/// <summary>A portable HaishinKit scene snapshot and its bundled resources.</summary>
/// <remarks>Resource keys are flat filenames. The reader only loads bytes and never extracts resources to disk.</remarks>
public sealed partial class SceneFile
{
    public const int MaximumResourceBytes = 128 * 1024 * 1024;
    public const int MaximumResourceCount = 256;
    public const int MaximumSnapshotBytes = 4 * 1024 * 1024;

    internal const int MaximumArchiveBytes = MaximumResourceBytes + 8 * 1024 * 1024;
    internal const string ManifestName = "manifest.json";
    internal const string SnapshotName = "scene.json";
    internal const string MediaPrefix = "media/";
    internal const string Format = "haishinkit.scene";
    internal const string Version = "0.2.0";
    internal const string RightsName = "rights.json";
    internal const string CreditsName = "CREDITS.txt";
    internal const int MaximumRightsBytes = 4 * 1024 * 1024;
    private static readonly DateTimeOffset ZipTimestamp = new(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false,
        MaxDepth = 128
    };

    private static readonly JsonSerializerOptions StrictSnapshotOptions = new(JsonOptions)
    {
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow
    };

    public ScreenObjectSnapshot Snapshot { get; }
    public SceneRights Rights { get; }

    /// <summary>Bundled resource bytes keyed by filename. Treat the byte arrays as read-only.</summary>
    public IReadOnlyDictionary<string, byte[]> Resources { get; }

    public SceneFile(ScreenObjectSnapshot snapshot, IReadOnlyDictionary<string, byte[]>? resources = null)
        : this(snapshot, resources, SceneRights.Empty, allowExternalSources: false) { }

    public SceneFile(ScreenObjectSnapshot snapshot, IReadOnlyDictionary<string, byte[]>? resources, SceneRights rights)
        : this(snapshot, resources, rights, allowExternalSources: true) { }

    private SceneFile(ScreenObjectSnapshot snapshot, IReadOnlyDictionary<string, byte[]>? resources, SceneRights rights,
        bool allowExternalSources)
    {
        ArgumentNullException.ThrowIfNull(rights);
        ArgumentNullException.ThrowIfNull(snapshot);
        var copiedResources = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        var canonicalNames = new Dictionary<string, string>(StringComparer.Ordinal);
        var caseKeys = new HashSet<string>(StringComparer.Ordinal);
        long resourceBytes = 0;
        if (resources is not null)
        {
            if (resources.Count > MaximumResourceCount)
                throw new InvalidDataException("The scene has too many resources.");
            foreach (var (name, bytes) in resources)
            {
                if (!IsResourceName(name) || bytes is null || !caseKeys.Add(ResourceCaseKey(name)))
                    throw new InvalidDataException("The scene has an invalid or colliding resource name.");
                resourceBytes += bytes.Length;
                if (resourceBytes > MaximumResourceBytes)
                    throw new InvalidDataException("The scene resources exceed the size limit.");
                canonicalNames.Add(name.Normalize(), name);
                copiedResources.Add(name, bytes);
            }
        }

        Snapshot = PrepareSnapshot(snapshot, canonicalNames, makePortable: !allowExternalSources, allowExternalSources, depth: 0);
        Resources = new ReadOnlyDictionary<string, byte[]>(copiedResources);
        Rights = rights.Validate(Resources);
    }

    /// <summary>Reads ZIP or standalone snapshot JSON from a file.</summary>
    public static SceneFile Read(string path)
    {
        using var input = File.OpenRead(path);
        return Read(input);
    }

    /// <summary>Reads ZIP or standalone snapshot JSON from the current position, leaving the stream open.</summary>
    public static SceneFile Read(Stream input) => ReadCollection(input).GetSingleScene();

    internal static SceneCollection ReadCollection(Stream input)
    {
        ArgumentNullException.ThrowIfNull(input);
        using var buffer = new MemoryStream();
        byte[] chunk = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            int count;
            while ((count = input.Read(chunk)) > 0)
            {
                if (buffer.Length + count > MaximumArchiveBytes)
                    throw new InvalidDataException("The scene archive exceeds the size limit.");
                buffer.Write(chunk, 0, count);
                if (buffer.Length > MaximumSnapshotBytes && !HasZipPrefix(buffer.GetBuffer()))
                    throw new InvalidDataException("The standalone snapshot exceeds the size limit.");
            }
            return ReadCollection(buffer.GetBuffer().AsMemory(0, (int)buffer.Length));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
    }

    /// <summary>Reads ZIP or standalone snapshot JSON from memory.</summary>
    public static SceneFile Read(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        return ReadCollection(bytes.AsMemory()).GetSingleScene();
    }

    internal static SceneCollection ReadCollection(ReadOnlyMemory<byte> bytes)
    {
        if (!HasZipPrefix(bytes.Span))
            return SceneCollection.FromLegacy(new SceneFile(DecodeSnapshot(bytes.Span)));

        var entries = SceneZip.ReadDirectory(bytes.Span);
        if (22 + entries.Sum(entry => StoredEntryLength(entry.Name, entry.Size)) > MaximumArchiveBytes)
            throw new InvalidDataException("The scene archive exceeds the STORE size limit.");
        var manifest = entries.Find(entry => entry.Name == ManifestName);
        bool current = manifest.Name is not null && IsCurrentManifest(manifest.Extract(bytes, 65536));
        if (current && !entries.Exists(entry => entry.Name == RightsName))
            return SceneCollection.DecodeArchive(bytes, entries);

        byte[]? snapshotJson = null;
        byte[]? rightsJson = null;
        bool hasCredits = false;
        var resources = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        long resourceBytes = 0;
        foreach (var entry in entries)
        {
            switch (entry.Name)
            {
                case SnapshotName:
                    snapshotJson = entry.Extract(bytes, MaximumSnapshotBytes);
                    break;
                case ManifestName:
                    break;
                case RightsName:
                    rightsJson = entry.Extract(bytes, MaximumRightsBytes);
                    break;
                case CreditsName:
                    _ = entry.Extract(bytes, MaximumRightsBytes);
                    hasCredits = true;
                    break;
                case MediaPrefix:
                    _ = entry.Extract(bytes, 0);
                    break;
                default:
                    if (!entry.Name.StartsWith(MediaPrefix, StringComparison.Ordinal) ||
                        !IsResourceName(entry.Name[MediaPrefix.Length..]) || resources.Count >= MaximumResourceCount)
                        throw new InvalidDataException("The scene archive has an unexpected entry.");
                    byte[] resource = entry.Extract(bytes, MaximumResourceBytes - (int)resourceBytes);
                    resourceBytes += resource.Length;
                    resources.Add(entry.Name[MediaPrefix.Length..], resource);
                    break;
            }
        }

        if (snapshotJson is null)
            throw new InvalidDataException("The scene archive has no scene.json.");
        if (current != (rightsJson is not null) || !current && hasCredits)
            throw new InvalidDataException("The scene manifest and rights entries do not match.");
        return SceneCollection.FromLegacy(new SceneFile(DecodeSnapshot(snapshotJson, strict: current), resources,
            rightsJson is null ? SceneRights.Empty : SceneRights.Decode(rightsJson), allowExternalSources: current));
    }

    /// <summary>Saves a 0.2.0 archive with all supplied resources, snapshots, and rights declarations.</summary>
    public byte[] Write() => WriteArchive(includeCredits: false);

    /// <summary>Saves the scene and optionally generates CREDITS.txt from its rights ledger.</summary>
    public byte[] Write(bool includeCredits) => WriteArchive(includeCredits);

    private byte[] WriteArchive(bool includeCredits) => new SceneCollection([this], 0).Write(includeCredits);

    /// <summary>Writes a portable ZIP to the current position, leaving the stream open.</summary>
    public void Write(Stream output)
    {
        ArgumentNullException.ThrowIfNull(output);
        output.Write(Write());
    }

    /// <summary>Writes the archive and optional generated credits, leaving the stream open.</summary>
    public void Write(Stream output, bool includeCredits)
    {
        ArgumentNullException.ThrowIfNull(output);
        output.Write(Write(includeCredits));
    }

    // Even relaxed System.Text.Json output escapes some non-ASCII scalars. For an oversized
    // snapshot, rewrite those escapes as UTF-8 without touching escapes required by JSON.
    // The serializer only emits backslashes inside strings. Consuming escapes as a unit
    // preserves literal backslashes (e.g. a string containing the characters \uD83D).
    internal static int CompactUnicodeEscapes(Span<byte> json)
    {
        int written = 0;
        for (int read = 0; read < json.Length;)
        {
            if (json[read] != (byte)'\\')
            {
                json[written++] = json[read++];
                continue;
            }

            int escapedBytes = ReadEscapedNonAscii(json[read..], out Rune scalar);
            if (escapedBytes != 0)
            {
                written += scalar.EncodeToUtf8(json[written..]);
                read += escapedBytes;
                continue;
            }

            // This is valid serializer output, so a backslash always has a following byte.
            json.Slice(read, 2).CopyTo(json[written..]);
            written += 2;
            read += 2;
        }
        return written;
    }

    private static int ReadEscapedNonAscii(ReadOnlySpan<byte> bytes, out Rune scalar)
    {
        scalar = default;
        if (!TryReadUnicodeEscape(bytes, out char first) || first < '\u0080')
            return 0;
        if (Rune.TryCreate(first, out scalar))
            return 6;

        return char.IsHighSurrogate(first) && TryReadUnicodeEscape(bytes[6..], out char second) &&
            Rune.TryCreate(first, second, out scalar) ? 12 : 0;
    }

    private static bool TryReadUnicodeEscape(ReadOnlySpan<byte> bytes, out char value)
    {
        value = default;
        if (bytes.Length < 6 || !bytes.StartsWith("\\u"u8) ||
            !Utf8Parser.TryParse(bytes.Slice(2, 4), out ushort parsed, out int consumed, 'X') || consumed != 4)
            return false;

        value = (char)parsed;
        return true;
    }

    private static bool HasZipPrefix(ReadOnlySpan<byte> bytes) => bytes.StartsWith("PK"u8);

    internal static long StoredEntryLength(string name, int bytes) => 76L + Encoding.UTF8.GetByteCount(name) * 2L + bytes;

    internal static void WriteEntry(ZipArchive archive, string name, ReadOnlySpan<byte> contents)
    {
        var entry = archive.CreateEntry(name, CompressionLevel.NoCompression);
        entry.LastWriteTime = ZipTimestamp;
        entry.ExternalAttributes = 0;
        using var writer = entry.Open();
        writer.Write(contents);
    }

    internal static ScreenObjectSnapshot DecodeSnapshot(ReadOnlySpan<byte> bytes, bool strict = false)
    {
        if (bytes.Length > MaximumSnapshotBytes)
            throw new InvalidDataException("The scene snapshot exceeds the size limit.");
        // Standalone snapshot JSON may have a UTF-8 BOM.
        if (bytes.StartsWith("\uFEFF"u8))
            bytes = bytes[3..];
        try
        {
            if (!strict)
            {
                // Legacy snapshots tolerated extra properties. Collection metadata must never be discarded.
                var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { MaxDepth = JsonOptions.MaxDepth });
                if (reader.Read())
                    RejectCollectionMetadata(ref reader);
            }
            return JsonSerializer.Deserialize<ScreenObjectSnapshot>(bytes, strict ? StrictSnapshotOptions : JsonOptions) ??
                throw new InvalidDataException("The scene snapshot is empty.");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("The scene snapshot is invalid.", exception);
        }
    }

    private static void RejectCollectionMetadata(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            reader.Skip();
            return;
        }

        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (reader.ValueTextEquals("resources"u8) || reader.ValueTextEquals("rights"u8) ||
                reader.ValueTextEquals("scenes"u8) || reader.ValueTextEquals("selectedIndex"u8))
                throw new InvalidDataException("A legacy snapshot contains collection metadata.");

            bool children = reader.ValueTextEquals("children"u8);
            if (!reader.Read())
                throw new JsonException("A snapshot property is missing its value.");
            if (children && reader.TokenType == JsonTokenType.StartArray)
            {
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                    RejectCollectionMetadata(ref reader);
            }
            else
                reader.Skip();
        }
    }
    private static bool IsCurrentManifest(byte[] bytes)
    {
        try
        {
            using var manifest = JsonDocument.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var root = manifest.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("format", out var format) ||
                format.ValueKind != JsonValueKind.String || !format.ValueEquals(Format) || !root.TryGetProperty("version", out var version))
                throw new InvalidDataException("The scene archive has an unsupported manifest.");
            if (version.ValueKind == JsonValueKind.String && version.ValueEquals(Version) && root.EnumerateObject().Count() == 2)
                return true;
            if (version.ValueKind == JsonValueKind.Number && version.TryGetInt32(out int value) && value == 1)
                return false;
            throw new InvalidDataException("The scene archive has an unsupported manifest version.");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("The scene manifest is invalid.", exception);
        }
    }

    private static ScreenObjectSnapshot PrepareSnapshot(ScreenObjectSnapshot node,
        IReadOnlyDictionary<string, string> canonicalNames, bool makePortable, bool allowExternalSources, int depth)
    {
        if (node is null || depth >= 63 || node.Type is null || node.Id is null || !double.IsFinite(node.CornerRadius) ||
            node.Elements is null || node.Children is null)
            throw new InvalidDataException("The scene contains an invalid or deeply nested snapshot.");
        makePortable &= node.Type is "screen" or "container" or "video" or "image" or "text" or "asset";
        SceneRights.ValidateText(node.Type, node.Id);
        var canonicalKeys = new HashSet<string>(StringComparer.Ordinal);
        var elements = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in node.Elements)
        {
            if (value is null)
                throw new InvalidDataException("The scene snapshot has a null element value.");
            SceneRights.ValidateText(name, value);
            if (!canonicalKeys.Add(name.Normalize()))
                throw new InvalidDataException("The scene snapshot contains equivalent element keys.");
            elements.Add(name, value);
        }
        if (makePortable && node.Type == "video")
            elements.TryAdd("videoGravity", "resizeAspect");
        if (node.Type is "image" or "asset")
        {
            if (!elements.TryGetValue("source", out var source))
                throw new InvalidDataException("The scene snapshot references missing packaged media.");
            if (node.Type != "image" || !source.StartsWith("data:", StringComparison.Ordinal))
            {
                string filename = source.StartsWith(MediaPrefix, StringComparison.Ordinal) ? source[MediaPrefix.Length..] : "";
                if (makePortable && !allowExternalSources && source.StartsWith("file:", StringComparison.OrdinalIgnoreCase) &&
                    Uri.TryCreate(source, UriKind.Absolute, out var file) && file.IsFile)
                {
                    string uriPath = file.AbsolutePath;
                    filename = Uri.UnescapeDataString(uriPath[(uriPath.LastIndexOf('/') + 1)..]);
                }
                if (IsResourceName(filename) && canonicalNames.TryGetValue(filename.Normalize(), out var name))
                {
                    if (makePortable)
                        elements["source"] = MediaPrefix + name;
                }
                else if (!allowExternalSources || source.StartsWith(MediaPrefix, StringComparison.Ordinal) ||
                    !IsExternalSource(source))
                    throw new InvalidDataException("The scene snapshot references missing or invalid packaged media.");
            }
        }

        var children = new ScreenObjectSnapshot[node.Children.Count];
        for (int index = 0; index < children.Length; ++index)
            children[index] = PrepareSnapshot(node.Children[index], canonicalNames, makePortable, allowExternalSources, depth + 1);
        return node with
        {
            Elements = new ReadOnlyDictionary<string, string>(elements),
            Children = Array.AsReadOnly(children)
        };
    }

    private static bool IsExternalSource(string source) =>
        source.StartsWith('/') || Path.IsPathFullyQualified(source) ||
        Uri.TryCreate(source, UriKind.Absolute, out var uri) &&
        uri.Scheme is "http" or "https" or "file" or "content" or "android.resource";

    internal static bool IsResourceName(string name) => name.Length > 0 && name is not ("." or "..") &&
        name.IndexOfAny(['/', '\\', ':', '\0']) < 0 && SceneZip.IsValidResourceNameEncoding(name, MediaPrefix.Length);

    // Canonical decomposition exposes Greek iota subscripts and dotted I to invariant casing.
    // Expand the remaining full Unicode case mappings that .NET invariant casing keeps as single code points.
    internal static string ResourceCaseKey(string name)
    {
        string lower = name.Normalize(NormalizationForm.FormD).ToLowerInvariant();
        var expanded = new StringBuilder(lower.Length);
        foreach (Rune rune in lower.EnumerateRunes())
        {
            switch (rune.Value)
            {
                case 0x00DF: expanded.Append("ss"); break;
                case 0x0131: expanded.Append('i'); break;
                case 0x0149: expanded.Append("ʼn"); break;
                case 0x0587: expanded.Append("եւ"); break;
                case 0x1E9A: expanded.Append("aʾ"); break;
                case 0xFB00: expanded.Append("ff"); break;
                case 0xFB01: expanded.Append("fi"); break;
                case 0xFB02: expanded.Append("fl"); break;
                case 0xFB03: expanded.Append("ffi"); break;
                case 0xFB04: expanded.Append("ffl"); break;
                case 0xFB05:
                case 0xFB06: expanded.Append("st"); break;
                case 0xFB13: expanded.Append("մն"); break;
                case 0xFB14: expanded.Append("մե"); break;
                case 0xFB15: expanded.Append("մի"); break;
                case 0xFB16: expanded.Append("վն"); break;
                case 0xFB17: expanded.Append("մխ"); break;
                default: expanded.Append(rune.ToString()); break;
            }
        }
        return expanded.ToString().ToUpperInvariant().ToLowerInvariant().Normalize();
    }
}
