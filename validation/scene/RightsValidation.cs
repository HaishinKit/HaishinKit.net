using System.IO.Compression;
using System.Text;
using System.Text.Json;
using HaishinKit.Mixer.Screens.Scene;

internal static class RightsValidation
{
    public static void Run(string? fixtureDirectory)
    {
        byte[] png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGNQSd8IAAHvAT0vDik8AAAAAElFTkSuQmCC");
        const string exactName = "\u0301clock.png";
        var clock = new SceneAssetRights("clock-face", "media/clock.png", "時計 🕒", ["作者"],
            License: new("LicenseRef-Example", "https://example.org/usage#clock", "Asset terms"), Modifications: "色を変更",
            Permissions: new(TemplateRedistribution: SceneAssetPermission.Denied, AppBundling: SceneAssetPermission.Allowed));
        var rights = new SceneRights([])
        {
            Scene = new("配信シーン", ["構成作者"], License: new("CC-BY-4.0",
                "https://creativecommons.org/licenses/by/4.0/", "Composition only"), Modifications: "Scene edits")
        };
        var countdown = Timer("countdown", "countdown", clock, png);
        var countup = Timer("countup2", "countup", clock with { Creators = ["作者"] }, (byte[])png.Clone());
        var inline = Snapshot("image", "inline", new Dictionary<string, string>
        {
            ["source"] = "data:image/png;base64," + Convert.ToBase64String(png)
        });
        var opaque = new LiveNode(Snapshot("future.overlay", "future", new Dictionary<string, string>
        {
            ["media"] = "media/opaque.json", ["field"] = "文字 🖼"
        }), countup) { Origin = (6, -2) };
        var root = new LiveNode(Snapshot("container", "scene"), countdown, opaque, new LiveNode(inline));
        var original = opaque.Snapshot;
        var initialResources = new Dictionary<string, byte[]>
        {
            ["opaque.json"] = """{ "media-format": "custom" }"""u8.ToArray(),
            ["unreferenced.pag"] = [17, 18, 19],
            [exactName] = [99]
        };

        var file = SceneFile.Capture(root, initialResources, rights);
        Check(file.Resources.Count == 4 && file.Rights.Assets.Count == 1 && file.Resources["clock.png"].SequenceEqual(png),
            "provider dedup and retained original resources");
        var placed = file.Snapshot.Children[1];
        Check(placed.LayoutMargin == new SceneInsets(-1, 8, 5, -2) && opaque.Snapshot == original &&
            placed.Children.Single().Id == "countup2", "nested origin and auto-sized opposite margins without mutation");
        Check(file.Snapshot.Children[2].Elements["source"] == inline.Elements["source"], "inline image held");

        using var output = new MemoryStream();
        file.Write(output, includeCredits: true);
        byte[] written = output.ToArray();
        var restored = SceneFile.Read(written);
        var parts = Parts(written);
        Check(parts.Count == 7 && parts.Keys.Count(name => name.StartsWith("media/")) == 4 &&
            !parts.ContainsKey("rights.json"), "complete entry set");
        var legacyParts = AsLegacyParts(written);
        Check(restored.Resources.All(entry => entry.Value.SequenceEqual(file.Resources[entry.Key])) &&
            restored.Rights.Scene?.Creators?.Single() == "構成作者" &&
            restored.Rights.Assets[0].Permissions?.TemplateRedistribution == SceneAssetPermission.Denied &&
            restored.Rights.Assets[0].License?.SpdxId == "LicenseRef-Example", "bytes and rights");
        string credits = Encoding.UTF8.GetString(parts["CREDITS.txt"]);
        Check(credits.StartsWith("Scene 1: scene\n配信シーン\n", StringComparison.Ordinal) &&
            credits.Contains("Asset terms") && credits.Contains("色を変更") && credits.Contains("https://example.org/usage#clock"),
            "generated credits composition first");
        var factory = new ScreenObjectFactory<object>();
        factory.Register("example.timer", (_, _, _) => countdown);
        var recaptured = SceneFile.Capture(factory.Create(restored), restored.Resources, restored.Rights);
        Check(JsonSerializer.Serialize(restored.Snapshot) == JsonSerializer.Serialize(recaptured.Snapshot) &&
            recaptured.Resources["opaque.json"].SequenceEqual(initialResources["opaque.json"]) &&
            JsonSerializer.Serialize(restored.Rights) == JsonSerializer.Serialize(recaptured.Rights),
            "materialized recapture with opaque nodes and whole prior ledger");

        string[] invalidLedgers =
        [
            "{}",
            """{"scene":{"id":"not-scene"},"assets":[]}""",
            """{"scene":{"license":{"spdxId":"CC0-1.0","extra":true}},"assets":[]}""",
            """{"assets":[{"id":"x","permissions":{"future":"allowed"}}]}""",
            """{"assets":[{"id":"x","permissions":{"templateRedistribution":"ALLOWED"}}]}""",
            """{"assets":[{"id":"x","id":"y"}]}""",
            """{"assets":[{"id":"\ud800"}]}""",
            """{"assets":[{"id":"x","mediaPath":"media/../unsafe"}]}"""
        ];
        foreach (string invalid in invalidLedgers)
        {
            Reject(() => SceneFile.Read(Repackage(legacyParts, invalid)), "invalid archive rights");
            try
            {
                _ = JsonSerializer.Deserialize<SceneRights>(invalid);
                throw new InvalidOperationException("General rights decoder accepted invalid data.");
            }
            catch (JsonException) { }
        }
        Check(JsonSerializer.Deserialize<SceneRights>(
            """{"assets":[{"id":"x","permissions":{"templateRedistribution":null}}]}""")?.Assets[0].Permissions?.TemplateRedistribution ==
            SceneAssetPermission.Unknown, "explicit nullable permission");
        Reject(() => SceneFile.Read(Encoding.UTF8.GetBytes(
            """{"type":"text","id":"duplicate","size":{"width":1,"height":1},"isVisible":true,"layoutMargin":{"top":0,"left":0,"bottom":0,"right":0},"horizontalAlignment":0,"verticalAlignment":0,"elements":{"value":"first","value":"second"},"children":[]}""")),
            "duplicate snapshot JSON key");
        const string sparsePermission = """{"assets":[{"id":"x","permissions":{"templateRedistribution":"unknown"}}]}""";
        var sparseRoundtrip = SceneFile.Read(Repackage(legacyParts, sparsePermission));
        using var sparseJson = JsonDocument.Parse(AsLegacyParts(sparseRoundtrip.Write())["rights.json"]);
        var sparse = sparseJson.RootElement.GetProperty("assets")[0].GetProperty("permissions");
        Check(sparse.EnumerateObject().Count() == 1 && sparse.GetProperty("templateRedistribution").GetString() == "unknown" &&
            sparseRoundtrip.Rights.Assets[0].Permissions?.LiveStreaming == SceneAssetPermission.Unknown,
            "unspecified remains omitted, explicitly unknown remains present");
        var ledgerJson = JsonSerializer.Serialize(restored.Rights);
        Check(JsonSerializer.Deserialize<SceneRights>(ledgerJson)?.Scene?.Title == "配信シーン", "strict public generic roundtrip");
        Reject(() => new SceneFile(root.Snapshot, null, new SceneRights([new("x", Title: "\ud800")])), "invalid programmatic Unicode");
        Reject(() => new SceneFile(root.Snapshot, initialResources, new SceneRights([new("exact", "media/Clock.png")])), "wrong media spelling");
        Reject(() => new SceneFile(root.Snapshot with { Elements = new Dictionary<string, string>
            { ["é"] = "one", ["e\u0301"] = "two" } }, null, rights), "equivalent elements keys");
        Reject(() => SceneFile.Read(Repackage(legacyParts, null)), "mandatory rights");
        Reject(() => SceneFile.Read(Repackage(legacyParts, ledgerJson,
            """{"format":"haishinkit.scene","version":"0.1.0"}""")), "unsupported semantic legacy version");

        Reject(() => SceneFile.Capture(root, new Dictionary<string, byte[]> { ["clock.png"] = [0] }), "resource byte conflict");
        Reject(() => SceneFile.Capture(root, new Dictionary<string, byte[]> { ["Clock.png"] = png }), "equivalent resource collision");
        CheckResourceCollection(root.Snapshot);
        Reject(() => SceneFile.Capture(root, baseRights: new SceneRights([clock with { Creators = ["e\u0301"] }])), "asset declaration conflict");
        var cyclic = new LiveNode(Snapshot("container", "cycle"));
        cyclic.LiveChildren.Add(cyclic);
        Reject(() => SceneFile.Capture(cyclic), "cycle");
        Reject(() => SceneFile.Capture(root, baseRights: new SceneRights(Enumerable.Range(0, 257).Select(n => new SceneAssetRights(n.ToString())).ToArray())),
            "ledger count cap");

        Reject(() => SceneFile.Capture(root, new Dictionary<string, byte[]> { ["../clock.png"] = png }), "invalid flat resource name");
        Reject(() => SceneFile.Capture(root, Enumerable.Range(0, 257).ToDictionary(n => $"asset-{n}.bin", _ => Array.Empty<byte>())),
            "provider resource count cap");
        var callbackError = new IOException("Fixture callback failed.");
        try
        {
            _ = SceneFile.Capture(new BrokenNode(root.Snapshot, callbackError));
            throw new InvalidOperationException("Provider failure was ignored.");
        }
        catch (IOException error) when (ReferenceEquals(error, callbackError)) { }

        var archiveLimit = AsLegacyParts(new SceneFile(root.Snapshot, null, rights).Write());
        archiveLimit["media/"] = [];
        for (int n = 0; n < SceneFile.MaximumResourceCount; ++n)
            archiveLimit[$"media/{n}.bin"] = [];
        Check(SceneFile.Read(Repackage(archiveLimit, """{"assets":[]}""")).Resources.Count == 256,
            "260 entries including media directory");
        archiveLimit["CREDITS.txt"] = [];
        Reject(() => SceneFile.Read(Repackage(archiveLimit, """{"assets":[]}""", includeCredits: true)),
            "261 archive entries");

        var exactIds = new SceneRights([new("é"), new("e\u0301"), new("É")]);
        Check(new SceneFile(root.Snapshot, null, exactIds).Rights.Assets.Count == 3, "ordinal asset IDs");
        var slashHeavy = new SceneRights([new("slashes", License: new(Terms: new string('/', 2_100_000)))]);
        Check(SceneFile.Read(new SceneFile(root.Snapshot, null, slashHeavy).Write()).Rights.Assets[0].License?.Terms?.Length == 2_100_000,
            "slash-heavy wire limits");
        var overLimit = new SceneFile(root.Snapshot, null, new SceneRights([new("long", Title: new string('a', 4 * 1024 * 1024))]));
        Reject(() => overLimit.Write(), "encoded ledger size limit");

        if (fixtureDirectory is not null)
        {
            Directory.CreateDirectory(fixtureDirectory);
            byte[] timers = SceneFile.Capture(new LiveNode(Snapshot("container", "scene") with { Size = new SceneSize(640, 360) }, countdown, countup), baseRights: rights).Write(true);
            File.WriteAllBytes(Path.Combine(fixtureDirectory, "clock.png"), png);
            File.WriteAllBytes(Path.Combine(fixtureDirectory, "dotnet-custom-timers.scene"), timers);
            const string referenceRights = """
            {"scene":{"title":"Reference","license":{"terms":"Composition only"}},"assets":[{"id":"clock-face","mediaPath":"media/clock.png","permissions":{"templateRedistribution":"unknown"}}]}
            """;
            var reference = Repackage(AsLegacyParts(timers), referenceRights);
            Check(SceneFile.Read(reference).Rights.Scene?.Title == "Reference", "independent wire ledger");
            File.WriteAllBytes(Path.Combine(fixtureDirectory, "wire-reference.scene"), reference);
        }
        Console.WriteLine("0.2.0 retention, strict rights, credits, provider capture, layout, conflicts and size checks passed.");
    }

    private static void CheckResourceCollection(ScreenObjectSnapshot snapshot)
    {
        const string name = "é.png";
        const string alias = "e\u0301.png";
        var image = Snapshot("image", "picture", new() { ["source"] = "media/" + alias });
        var node = new ProviderNode(image, new(new Dictionary<string, byte[]> { [name] = [1] }, [new("picture", "media/" + name)]));
        var resources = new Dictionary<string, byte[]> { ["z.png"] = [2], ["A.png"] = [3] };
        var captured = SceneFile.Capture(node, resources);
        resources.Clear();
        Check(captured.Resources.Keys.SequenceEqual(["A.png", "z.png", name]) &&
            captured.Snapshot.Elements["source"] == "media/" + alias &&
            captured.Rights.Assets.Single().MediaPath == "media/" + name,
            "capture owns the sorted map and preserves source and rights spelling");
        Reject(() => SceneFile.Capture(node, new Dictionary<string, byte[]> { [alias] = [1] }),
            "equivalent provider and base names with matching bytes");
        Reject(() => SceneFile.Capture(node, baseRights: new SceneRights([new("other", "media/" + alias)])),
            "rights must use the exact resource spelling");
        var legacy = AsLegacyParts(captured.Write());
        legacy["media/" + alias] = [1];
        Reject(() => SceneFile.Read(Repackage(legacy, """{"assets":[]}""")), "equivalent legacy resource names");

        // Two distinct string objects can compare equal under the scene's ordinal rules.
        var repeated = new Dictionary<string, byte[]>(ReferenceEqualityComparer.Instance)
        {
            [name] = [1], [new string(name.AsSpan())] = [1]
        };
        Reject(() => new SceneFile(snapshot, repeated), "identical ordinal keys outside capture");

        // Share one buffer across logical names to exercise the byte limit without allocating 128 MiB.
        var chunk = new byte[SceneFile.MaximumResourceBytes / SceneFile.MaximumResourceCount];
        var full = Enumerable.Range(0, SceneFile.MaximumResourceCount).ToDictionary(n => $"{n}.bin", _ => chunk);
        var extra = new Dictionary<string, byte[]> { ["0.bin"] = (byte[])chunk.Clone() };
        var provider = new ProviderNode(snapshot, new(extra, []));
        var atLimit = SceneFile.Capture(provider, full);
        Check(atLimit.Resources.Count == SceneFile.MaximumResourceCount && ReferenceEquals(atLimit.Resources["0.bin"], chunk),
            "identical capture bytes at both limits retain the first buffer");
        extra["extra.bin"] = [];
        Reject(() => SceneFile.Capture(provider, full), "one provider name over the count limit");
        full.Remove("0.bin");
        extra.Clear();
        extra["extra.bin"] = new byte[chunk.Length + 1];
        Reject(() => SceneFile.Capture(provider, full), "one provider byte over the size limit");
        full["extra.bin"] = extra["extra.bin"];
        Reject(() => new SceneFile(snapshot, full), "one constructor byte over the size limit");
    }

    private static ProviderNode Timer(string id, string mode, SceneAssetRights asset, byte[] png) =>
        new(Snapshot("example.timer", id, new Dictionary<string, string>
        {
            ["mode"] = mode, ["durationMilliseconds"] = "300000", ["elapsedMilliseconds"] = "12000",
            ["isRunning"] = "false", ["clockImage"] = "media/clock.png", ["clockAssetId"] = "clock-face"
        }), new SceneResources(new Dictionary<string, byte[]> { ["clock.png"] = png }, [asset]));

    private static ScreenObjectSnapshot Snapshot(string type, string id, Dictionary<string, string>? elements = null) =>
        new(type, id, new(0, 0), true, new(1, 2, 3, 4), 0, 0, elements ?? [], []);

    private class LiveNode(ScreenObjectSnapshot snapshot, params ISceneCaptureNode[] children) : ISceneCaptureNode
    {
        public ScreenObjectSnapshot Snapshot { get; } = snapshot;
        public List<ISceneCaptureNode> LiveChildren { get; } = [.. children];
        public IReadOnlyList<ISceneCaptureNode> Children => LiveChildren;
        public (int X, int Y) Origin { get; init; }
        public (int X, int Y) FrameOrigin => Origin;
    }

    private sealed class ProviderNode(ScreenObjectSnapshot snapshot, SceneResources resources) : LiveNode(snapshot), ISceneResourceProvider
    {
        public SceneResources GetSceneResources() => resources;
    }

    private sealed class BrokenNode(ScreenObjectSnapshot snapshot, IOException failure) : LiveNode(snapshot), ISceneResourceProvider
    {
        public SceneResources GetSceneResources() => throw failure;
    }

    private static Dictionary<string, byte[]> AsLegacyParts(byte[] archive)
    {
        var parts = Parts(archive);
        var entry = System.Text.Json.Nodes.JsonNode.Parse(parts["scene.json"])!["scenes"]![0]!.AsObject();
        var resources = entry["resources"]!.AsObject();
        var legacy = resources.ToDictionary(pair => "media/" + pair.Key, pair => parts[pair.Value!.GetValue<string>()]);
        legacy["rights.json"] = JsonSerializer.SerializeToUtf8Bytes(entry["rights"]);
        entry.Remove("rights");
        entry.Remove("resources");
        legacy["scene.json"] = JsonSerializer.SerializeToUtf8Bytes(entry);
        return legacy;
    }

    private static Dictionary<string, byte[]> Parts(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes);
        using var zip = new ZipArchive(stream);
        return zip.Entries.ToDictionary(entry => entry.FullName, entry =>
        {
            using var input = entry.Open();
            using var result = new MemoryStream();
            input.CopyTo(result);
            return result.ToArray();
        });
    }

    private static byte[] Repackage(Dictionary<string, byte[]> entries, string? ledger,
        string manifest = """{"format":"haishinkit.scene","version":"0.2.0"}""", bool includeCredits = false)
    {
        using var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            Write("manifest.json", Encoding.UTF8.GetBytes(manifest));
            foreach (var (name, value) in entries)
                if (name is not ("manifest.json" or "rights.json") && (name != "CREDITS.txt" || includeCredits))
                    Write(name, value);
            if (ledger is not null)
                Write("rights.json", Encoding.UTF8.GetBytes(ledger));

            void Write(string name, byte[] bytes)
            {
                using var entry = archive.CreateEntry(name).Open();
                entry.Write(bytes);
            }
        }
        return output.ToArray();
    }

    private static void Check(bool condition, string description)
    {
        if (!condition) throw new InvalidOperationException(description);
    }

    private static void Reject(Action operation, string description)
    {
        try { operation(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Expected rejection: " + description);
    }
}
