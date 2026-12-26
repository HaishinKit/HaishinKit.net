using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using static HaishinKit.Mixer.Screens.Scene.SceneFile;

namespace HaishinKit.Mixer.Screens.Scene;

/// <summary>Ordered portable scenes and their zero-based selection.</summary>
public sealed class SceneCollection
{
    public const int MaximumSceneCount = 256;
    public const int MaximumCollectionBytes = 8 * 1024 * 1024;

    public IReadOnlyList<SceneFile> Scenes { get; }
    public int SelectedIndex { get; }

    public SceneCollection(IEnumerable<SceneFile> scenes, int selectedIndex)
    {
        ArgumentNullException.ThrowIfNull(scenes);
        var items = scenes.Take(MaximumSceneCount + 1).ToArray();
        if (items.Length is 0 or > MaximumSceneCount || (uint)selectedIndex >= (uint)items.Length)
            throw new InvalidDataException("The scene count or selected index is invalid.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var scene in items)
        {
            if (scene is null || scene.Snapshot.Id.Length == 0 || !ids.Add(scene.Snapshot.Id))
                throw new InvalidDataException("The collection has an empty or duplicate scene ID.");
        }
        Scenes = Array.AsReadOnly(items);
        SelectedIndex = selectedIndex;
    }

    private SceneCollection(SceneFile scene) => Scenes = Array.AsReadOnly(new[] { scene });

    internal static SceneCollection FromLegacy(SceneFile scene) => new(scene);

    public static SceneCollection Read(string path)
    {
        using var input = File.OpenRead(path);
        return Read(input);
    }

    public static SceneCollection Read(Stream input) => ReadCollection(input);

    public static SceneCollection Read(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        return ReadCollection(bytes.AsMemory());
    }

    internal SceneFile GetSingleScene() => Scenes.Count == 1 ? Scenes[0] :
        throw new InvalidDataException("Use SceneCollection.Read to open an archive containing multiple scenes.");

    public void Write(Stream output, bool includeCredits = false)
    {
        ArgumentNullException.ThrowIfNull(output);
        output.Write(Write(includeCredits));
    }

    public byte[] Write(bool includeCredits = false)
    {
        var media = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
        using var buffer = new MemoryStream();
        using var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JsonOptions.Encoder });
        long logicalBytes = 0;
        writer.WriteStartObject();
        writer.WriteNumber("selectedIndex", SelectedIndex);
        writer.WriteStartArray("scenes");
        foreach (var scene in Scenes)
        {
            if (scene.Snapshot.Id.Length == 0)
                throw new InvalidDataException("The collection has an empty scene ID.");
            var snapshot = EncodeSnapshot(scene.Snapshot);
            using var document = Parse(snapshot);
            writer.WriteStartObject();
            foreach (var property in document.RootElement.EnumerateObject())
            {
                writer.WritePropertyName(property.Name);
                // Copy the validated representation without re-escaping supplementary Unicode.
                writer.WriteRawValue(property.Value.GetRawText(), skipInputValidation: true);
            }
            writer.WriteStartObject("resources");
            foreach (var (name, bytes) in scene.Resources)
            {
                CountLogicalBytes(ref logicalBytes, bytes.Length);
                string path = MediaPrefix + Digest(bytes) + "." + Extension(name);
                if (media.TryGetValue(path, out var existing))
                {
                    if (!existing.AsSpan().SequenceEqual(bytes))
                        throw new InvalidDataException("Two scene resources have the same physical path.");
                }
                else
                {
                    if (media.Count == MaximumResourceCount)
                        throw new InvalidDataException("The collection has too many physical resources.");
                    media.Add(path, bytes);
                }
                writer.WriteString(name, path);
            }
            writer.WriteEndObject();
            writer.WritePropertyName("rights");
            writer.WriteRawValue(LimitJson(scene.Rights.Encode(), MaximumRightsBytes));
            writer.WriteEndObject();
            writer.Flush();
            // A JSON Unicode escape can occupy at most three times its compact UTF-8 length.
            if (buffer.Length > 3L * MaximumCollectionBytes)
                throw new InvalidDataException("The collection JSON exceeds its size limit.");
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
        writer.Flush();
        var json = LimitJson(buffer.ToArray(), MaximumCollectionBytes);
        byte[] manifest = Encoding.UTF8.GetBytes($$"""{"format":"{{Format}}","version":"{{SceneFile.Version}}"}""");
        byte[]? credits = includeCredits ? GenerateCredits() : null;
        long archiveLength = 22 + StoredEntryLength(ManifestName, manifest.Length) +
            StoredEntryLength(SnapshotName, json.Length);
        if (credits is not null)
            archiveLength += StoredEntryLength(CreditsName, credits.Length);
        foreach (var (path, bytes) in media)
            archiveLength += StoredEntryLength(path, bytes.Length);
        CheckArchiveLength(archiveLength);

        using var output = new MemoryStream((int)archiveLength);
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true, Encoding.UTF8))
        {
            WriteEntry(archive, ManifestName, manifest);
            foreach (var (path, bytes) in media)
                WriteEntry(archive, path, bytes);
            WriteEntry(archive, SnapshotName, json);
            if (credits is not null)
                WriteEntry(archive, CreditsName, credits);
        }
        CheckArchiveLength(output.Length);
        return output.ToArray();
    }

    internal static SceneCollection DecodeArchive(ReadOnlyMemory<byte> bytes, IReadOnlyList<SceneZip.Entry> entries)
    {
        var physical = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        byte[]? json = null;
        long physicalBytes = 0;
        foreach (var entry in entries)
        {
            switch (entry.Name)
            {
                case ManifestName:
                    break;
                case SnapshotName:
                    json = entry.Extract(bytes, MaximumCollectionBytes);
                    break;
                case CreditsName:
                    _ = entry.Extract(bytes, MaximumRightsBytes);
                    break;
                case MediaPrefix:
                    _ = entry.Extract(bytes, 0);
                    break;
                default:
                    if (!entry.Name.StartsWith(MediaPrefix, StringComparison.Ordinal) ||
                        physical.Count >= MaximumResourceCount)
                        throw new InvalidDataException("The collection has an unexpected archive entry.");
                    CountLogicalBytes(ref physicalBytes, entry.Size);
                    byte[] contents = entry.Extract(bytes, entry.Size);
                    string name = entry.Name[MediaPrefix.Length..];
                    if (name != Digest(contents) + "." + Extension(name))
                        throw new InvalidDataException("A physical resource path does not match its contents.");
                    physical.Add(entry.Name, contents);
                    break;
            }
        }
        if (json is null)
            throw new InvalidDataException("The collection has no scene.json.");
        try
        {
            using var document = Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 2 ||
                !root.TryGetProperty("selectedIndex", out var index) || index.ValueKind != JsonValueKind.Number ||
                !index.TryGetInt32(out int selectedIndex) || !root.TryGetProperty("scenes", out var scenes) ||
                scenes.ValueKind != JsonValueKind.Array || scenes.GetArrayLength() is 0 or > MaximumSceneCount ||
                (uint)selectedIndex >= (uint)scenes.GetArrayLength())
                throw new InvalidDataException("The collection has invalid metadata.");
            var result = new List<SceneFile>();
            var used = new HashSet<string>(StringComparer.Ordinal);
            long logicalBytes = 0;
            foreach (var entry in scenes.EnumerateArray())
                result.Add(DecodeScene(entry, physical, used, ref logicalBytes));
            if (used.Count != physical.Count)
                throw new InvalidDataException("The collection has unmapped physical resources.");
            return new(result, selectedIndex);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or ArgumentException)
        {
            throw new InvalidDataException("The scene collection JSON is invalid.", exception);
        }
    }

    private static SceneFile DecodeScene(JsonElement entry, Dictionary<string, byte[]> physical,
        HashSet<string> used, ref long logicalBytes)
    {
        if (entry.ValueKind != JsonValueKind.Object ||
            !entry.TryGetProperty("resources", out var map) || map.ValueKind != JsonValueKind.Object ||
            !entry.TryGetProperty("rights", out var rights) || rights.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("The scene entry is missing its resources or rights.");
        ResourceCollector.CheckCount(map.GetPropertyCount());
        var resources = new ResourceCollector();
        foreach (var item in map.EnumerateObject())
        {
            string name = item.Name;
            string? path = item.Value.ValueKind == JsonValueKind.String ? item.Value.GetString() : null;
            if (path is null || !physical.TryGetValue(path, out var bytes) ||
                !path.EndsWith("." + Extension(name), StringComparison.Ordinal))
                throw new InvalidDataException("The scene resource map contains an invalid mapping.");
            CountLogicalBytes(ref logicalBytes, bytes.Length);
            resources.Add(name, bytes);
            used.Add(path);
        }
        using var snapshot = new MemoryStream();
        using (var writer = new Utf8JsonWriter(snapshot, new JsonWriterOptions { Encoder = JsonOptions.Encoder }))
        {
            writer.WriteStartObject();
            foreach (var property in entry.EnumerateObject())
            {
                switch (property.Name)
                {
                    case "resources":
                    case "rights":
                        break;
                    case "type":
                    case "id":
                    case "size":
                    case "isVisible":
                    case "layoutMargin":
                    case "horizontalAlignment":
                    case "verticalAlignment":
                    case "elements":
                    case "children":
                    case "cornerRadius":
                        property.WriteTo(writer);
                        break;
                    default:
                        throw new InvalidDataException("The scene entry contains unknown metadata.");
                }
            }
            writer.WriteEndObject();
        }
        var ledger = SceneRights.Decode(LimitJson(Encoding.UTF8.GetBytes(rights.GetRawText()), MaximumRightsBytes));
        return new SceneFile(DecodeSnapshot(LimitJson(snapshot.ToArray(), MaximumSnapshotBytes), strict: true),
            resources, ledger, allowExternalSources: true);
    }

    private static JsonDocument Parse(ReadOnlyMemory<byte> bytes) =>
        JsonDocument.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 132 });

    private static byte[] EncodeSnapshot(ScreenObjectSnapshot snapshot)
    {
        try
        {
            return LimitJson(JsonSerializer.SerializeToUtf8Bytes(snapshot, JsonOptions), MaximumSnapshotBytes);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("The scene snapshot is invalid.", exception);
        }
    }

    private static byte[] LimitJson(byte[] json, int limit)
    {
        if (json.Length <= limit)
            return json;
        int length = CompactUnicodeEscapes(json);
        if (length > limit)
            throw new InvalidDataException("The scene JSON exceeds its size limit.");
        return json.AsSpan(0, length).ToArray();
    }

    private static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static string Extension(string name)
    {
        int dot = name.LastIndexOf('.');
        if (dot < 0 || name.Length - dot - 1 is < 1 or > 16)
            return "bin";
        var extension = name.AsSpan(dot + 1);
        foreach (char character in extension)
        {
            if (!char.IsAsciiLetterOrDigit(character))
                return "bin";
        }
        return extension.ToString().ToLowerInvariant();
    }

    private static void CountLogicalBytes(ref long total, int count)
    {
        total += count;
        if (total > MaximumResourceBytes)
            throw new InvalidDataException("The collection exceeds the media size limit.");
    }

    private static void CheckArchiveLength(long length)
    {
        if (length > MaximumArchiveBytes)
            throw new InvalidDataException("The collection exceeds the archive size limit.");
    }

    private byte[] GenerateCredits()
    {
        using var credits = new MemoryStream();
        for (int index = 0; index < Scenes.Count; index++)
        {
            var scene = Scenes[index];
            string text = $"Scene {index + 1}: {scene.Snapshot.Id}\n{scene.Rights.FormatCredits()}\n";
            int count = Encoding.UTF8.GetByteCount(text);
            if (credits.Length + count > MaximumRightsBytes)
                throw new InvalidDataException("The collection credits exceed the size limit.");
            credits.Write(Encoding.UTF8.GetBytes(text));
        }
        return credits.ToArray();
    }
}
