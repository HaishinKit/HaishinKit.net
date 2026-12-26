using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using HaishinKit.Mixer.Screens.Scene;

internal static class CollectionProbe
{
    public static void Run(string? fixtureDirectory)
    {
        byte[] shared = [1, 2, 3];
        const string logical = "背景.png";
        var snapshot = new ScreenObjectSnapshot("future.overlay", "é", new(320, 240), true, new(1, 2, 3, 4),
            0, 0, new Dictionary<string, string> { ["asset"] = "media/" + logical }, []);
        var first = new SceneFile(snapshot, new Dictionary<string, byte[]> { [logical] = shared, ["same.bin"] = shared },
            new SceneRights([new("asset", "media/" + logical, "第一", Permissions: new(TemplateRedistribution: SceneAssetPermission.Denied))]));
        var second = new SceneFile(snapshot with { Id = "e\u0301" }, new Dictionary<string, byte[]>
        {
            [logical] = [4], ["alias.PNG"] = shared, ["unknown.拡張子"] = shared
        }, new SceneRights([new("asset", "media/" + logical, "第二")]));
        var file = new SceneCollection([first, second], 1);
        byte[] encoded = file.Write(includeCredits: true);
        var restored = SceneCollection.Read(encoded);
        Check(restored.SelectedIndex == 1 && restored.Scenes.Select(scene => scene.Snapshot.Id).SequenceEqual(["é", "e\u0301"]),
            "selected index, order, and exact IDs");
        Check(restored.Scenes[0].Resources[logical].SequenceEqual(shared) && restored.Scenes[1].Resources[logical].SequenceEqual(new byte[] { 4 }) &&
            restored.Scenes[0].Rights.Assets.Single().Title == "第一" && restored.Scenes[1].Rights.Assets.Single().Title == "第二" &&
            restored.Scenes[0].Snapshot.Elements["asset"] == "media/" + logical, "per-scene data and opaque logical references");
        Reject(() => SceneFile.Read(encoded), "single scene API rejects a collection");
        Reject(() => new SceneCollection([first, first], 0), "duplicate scene ID");
        Reject(() => new SceneCollection([first], 1), "selection out of range");
        Reject(() => new SceneCollection([], 0), "empty collection");

        using var archive = new ZipArchive(new MemoryStream(encoded), ZipArchiveMode.Read);
        var paths = archive.Entries.Where(entry => entry.FullName.StartsWith("media/", StringComparison.Ordinal)).Select(entry => entry.FullName).ToArray();
        string hash = Convert.ToHexStringLower(SHA256.HashData(shared));
        Check(paths.Length == 3 && paths.Contains("media/" + hash + ".png") && paths.Contains("media/" + hash + ".bin") &&
            archive.GetEntry("rights.json") is null, "physical dedup by digest and normalized extension");
        Check(SceneCollection.Read(Repack(archive)).Scenes.Count == 2, "DEFLATE collection");
        Reject(() => SceneCollection.Read(Repack(archive, root => root["selectedIndex"] = 2)), "invalid selection on read");
        Reject(() => SceneCollection.Read(Repack(archive, root => root["extra"] = true)), "unknown root metadata");
        Reject(() => SceneCollection.Read(Repack(archive, root => root["scenes"]![0]!["extra"] = true)), "unknown scene metadata");
        Reject(() => SceneCollection.Read(Repack(archive, root => root["scenes"]![0]!["rights"]!["extra"] = true)), "unknown ledger field");
        Reject(() => SceneCollection.Read(Repack(archive, root => root["scenes"]![0]!["resources"]![logical] = paths.First(p => p.EndsWith(".bin")))),
            "extension mismatch");
        Reject(() => SceneCollection.Read(Repack(archive, root =>
        {
            var resources = root["scenes"]![0]!["resources"]!;
            resources["SAME.bin"] = resources["same.bin"]!.DeepClone();
        })), "case collision despite identical physical resources");
        Reject(() => SceneCollection.Read(Repack(archive, root =>
        {
            var resources = root["scenes"]![0]!["resources"]!.AsObject();
            while (resources.Count <= SceneFile.MaximumResourceCount)
                resources[$"{resources.Count}.bin"] = resources["same.bin"]!.DeepClone();
        })), "logical resource count limit despite physical deduplication");
        Reject(() => SceneCollection.Read(Repack(archive, root => root["scenes"]![1]!["resources"]!.AsObject().Remove(logical))),
            "unmapped physical resource");
        Reject(() => SceneCollection.Read(Repack(archive, replaceMedia: paths[0])), "physical hash mismatch");
        Reject(() => SceneFile.Read(JsonSerializer.SerializeToUtf8Bytes(JsonNode.Parse(
            JsonSerializer.SerializeToUtf8Bytes(snapshot))!.AsObject().WithRights())), "standalone snapshot with collection rights");
        Reject(() => SceneCollection.Read(Repack(archive, root =>
        {
            root["scenes"]![0]!["children"]!.AsArray().Add(JsonNode.Parse(JsonSerializer.Serialize(snapshot))!.AsObject().WithRights());
        })), "unknown metadata on a nested snapshot");
        var legacy = JsonNode.Parse(JsonSerializer.Serialize(snapshot))!.AsObject();
        legacy["children"]!.AsArray().Add(JsonNode.Parse(JsonSerializer.Serialize(snapshot))!.AsObject().WithRights());
        Reject(() => SceneFile.Read(JsonSerializer.SerializeToUtf8Bytes(legacy)), "legacy child with collection rights");
        legacy["children"]![0]!.AsObject().Remove("rights");
        legacy["children"]![0]!["elements"]!["rights"] = "custom element";
        Check(SceneFile.Read(JsonSerializer.SerializeToUtf8Bytes(legacy)).Snapshot.Children[0].Elements["rights"] ==
            "custom element", "legacy custom element with a reserved metadata name");
        byte[] large = new byte[SceneFile.MaximumResourceBytes / 2 + 1];
        var one = new SceneFile(snapshot, new Dictionary<string, byte[]> { [logical] = large });
        var two = new SceneFile(snapshot with { Id = "second" }, one.Resources);
        Reject(() => new SceneCollection([one, two], 0).Write(), "aggregate logical bytes before deduplication");

        if (fixtureDirectory is not null)
        {
            Directory.CreateDirectory(fixtureDirectory);
            File.WriteAllBytes(Path.Combine(fixtureDirectory, "dotnet-collection.scene"), encoded);
        }
        Console.WriteLine("Multiscene wire structure, logical media and rights, integrity, and limits passed.");
    }

    private static JsonObject WithRights(this JsonObject node)
    {
        node["rights"] = JsonNode.Parse("""{"assets":[{"id":"retained"}]}""");
        return node;
    }

    private static byte[] Repack(ZipArchive source, Action<JsonObject>? mutate = null, string? replaceMedia = null)
    {
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var entry in source.Entries)
            {
                using var input = entry.Open();
                using var writer = zip.CreateEntry(entry.FullName, CompressionLevel.Optimal).Open();
                if (entry.FullName == "scene.json" && mutate is not null)
                {
                    var root = JsonNode.Parse(input)!.AsObject();
                    mutate(root);
                    JsonSerializer.Serialize(writer, root);
                }
                else if (entry.FullName == replaceMedia)
                    writer.WriteByte(99);
                else
                    input.CopyTo(writer);
            }
        }
        return output.ToArray();
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private static void Reject(Action action, string message)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException(message);
    }
}
