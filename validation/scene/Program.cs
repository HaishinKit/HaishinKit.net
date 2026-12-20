using System.IO.Compression;
using System.Text;
using System.Text.Json;
using HaishinKit.Mixer.Screens.Scene;

var fixturePath = Path.Combine(AppContext.BaseDirectory, "android_scene_deflate.scene");
var fixture = SceneFile.Read(fixturePath);
var root = fixture.Snapshot;
Expect(root is { Type: "container", Id: "root", IsVisible: false, HorizontalAlignment: 2, VerticalAlignment: 1 } &&
    root.Size == new SceneSize(320, 180) && root.LayoutMargin == new SceneInsets(11, 22, 33, 44) &&
    root.CornerRadius == 0, "Android root and layout");
var camera = root.Children.Single(node => node.Id == "camera");
var overlay = root.Children.Single(node => node.Id == "overlay");
var caption = overlay.Children.Single(node => node.Id == "caption");
var logo = overlay.Children.Single(node => node.Id == "logo");
Expect(camera.Elements["track"] == "1" && camera.Elements["videoGravity"] == "resizeAspect", "Android camera track and default gravity");
Expect(caption.Elements["value"] == "字幕 🎥\nHaishinKit" && caption.Elements["fontSize"] == "24.5" &&
    caption.Elements["color"] == "#8044AAFF", "Android nested caption, color and text encoding");
Expect(logo.Elements["source"].StartsWith("data:image/png;base64,", StringComparison.Ordinal) &&
    Convert.FromBase64String(logo.Elements["source"].Split(',')[1]).AsSpan().StartsWith(new byte[] { 137, 80, 78, 71 }), "Android PNG image");
Expect(fixture.Resources.Count == 1 && fixture.Resources["movie.bin"].AsSpan().SequenceEqual(new byte[] { 0, 1, 2, 3 }),
    "Android DEFLATE media payload");

var unknown = root with
{
    Type = "foreignLayer",
    Id = "foreign",
    IsVisible = true,
    CornerRadius = 3.123456789,
    Elements = new Dictionary<string, string> { ["customResource"] = "media/movie.bin", ["customValue"] = "§" },
    Children = [caption, logo]
};
var scene = new SceneFile(root with { Children = [camera, overlay, unknown] }, fixture.Resources);
byte[] encoded = scene.Write();
Expect(encoded.AsSpan().SequenceEqual(scene.Write()), "deterministic C# archive");
using var output = new MemoryStream();
scene.Write(output);
Expect(output.ToArray().AsSpan().SequenceEqual(encoded), "stream encoding and leave-open behavior");
output.Position = 0;
var reloaded = SceneFile.Read(output);
var restoredUnknown = reloaded.Snapshot.Children.Single(node => node.Id == "foreign");
Expect(restoredUnknown.Type == unknown.Type && restoredUnknown.IsVisible && restoredUnknown.CornerRadius == unknown.CornerRadius &&
    restoredUnknown.Children.Select(node => node.Id).SequenceEqual(unknown.Children.Select(node => node.Id)) &&
    restoredUnknown.Elements.SequenceEqual(unknown.Elements) &&
    reloaded.Resources["movie.bin"].AsSpan().SequenceEqual(fixture.Resources["movie.bin"]), "unknown subtree and its material survive C# round-trip");

var factory = new ScreenObjectFactory<string>();
factory.Register("text", (node, _, _) => node.Elements["value"]);
factory.Register("container", (node, children, source) =>
{
    Expect(ReferenceEquals(source, reloaded) && source.Resources["movie.bin"].SequenceEqual(new byte[] { 0, 1, 2, 3 }),
        "materialization supplies the original source and bundled bytes");
    Expect(children.Select(child => child.Snapshot.Id).SequenceEqual(node.Children.Select(child => child.Id)),
        "materialized children match original order");
    return string.Join(",", children.Select(child => child.Value).Where(value => value is not null));
});
factory.Register("ForeignLayer", (_, _, _) => throw new InvalidOperationException("Type matching must be case-sensitive."));
factory.Register("video", (_, _, _) => null);
var materialized = factory.Create(reloaded);
Expect(ReferenceEquals(materialized.Snapshot, reloaded.Snapshot) && materialized.Value == caption.Elements["value"],
    "materialization builds descendants before containers");
Expect(materialized.Children[0].Value is null, "a creator can decline to materialize a node");
var opaque = materialized.Children[2];
Expect(ReferenceEquals(opaque.Snapshot, restoredUnknown) && opaque.Value is null &&
    opaque.Children[0].Value == caption.Elements["value"] && opaque.Children[1].Value is null &&
    opaque.Snapshot.Elements["customResource"] == "media/movie.bin", "opaque parent and children remain accessible");
factory.Register("text", (_, _, _) => "replacement");
Expect(factory.Create(reloaded).Value == "replacement" && materialized.Value == caption.Elements["value"],
    "replacement registration affects subsequent results only");

using var archive = new ZipArchive(new MemoryStream(encoded), ZipArchiveMode.Read);
Expect(archive.Entries.Select(entry => entry.FullName).SequenceEqual(["manifest.json", "media/" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(fixture.Resources["movie.bin"])) + ".bin", "scene.json"]),
    "canonical Swift/Kotlin ZIP paths");
using var manifest = JsonDocument.Parse(archive.GetEntry("manifest.json")!.Open());
Expect(manifest.RootElement.GetProperty("format").GetString() == "haishinkit.scene" &&
    manifest.RootElement.GetProperty("version").GetString() == "0.2.0", "Swift/Kotlin manifest format");
Expect(archive.Entries.All(entry => entry.CompressedLength == entry.Length), "Swift-compatible ZIP STORE output");
using var snapshotReader = archive.GetEntry("scene.json")!.Open();
using var snapshot = JsonDocument.Parse(snapshotReader);
var entrySnapshot = snapshot.RootElement.GetProperty("scenes")[0];
Expect(entrySnapshot.GetProperty("id").GetString() == "root" &&
    entrySnapshot.GetProperty("layoutMargin").GetProperty("left").GetInt32() == 22, "camelCase snapshot fields in a collection entry");

byte[] standalone = JsonSerializer.SerializeToUtf8Bytes(root);
Expect(SceneFile.Read(standalone).Snapshot.Id == "root", "standalone JSON");
byte[] legacySnapshot = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(standalone)
    .Replace("\"type\":", "\"cornerRadius\":null,\"type\":", StringComparison.Ordinal));
var legacyScene = SceneFile.Read(MakeZip(legacySnapshot, null));
Expect(legacyScene.Snapshot.CornerRadius == 0 && legacyScene.Snapshot.Children.All(node => node.CornerRadius == 0),
    "explicit null corner radius from earlier Windows and Swift writers");

string japaneseText = new('字', 800_000);
byte[] japaneseJson = JsonSerializer.SerializeToUtf8Bytes(unknown with
{
    Elements = new Dictionary<string, string> { ["value"] = japaneseText }
}, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
Expect(japaneseJson.Length < SceneFile.MaximumSnapshotBytes, "input snapshot fits the portable size limit");
var japaneseRoundTrip = SceneFile.Read(SceneFile.Read(japaneseJson).Write());
Expect(japaneseRoundTrip.Snapshot.Elements["value"] == japaneseText, "large UTF-8 scene remains within the portable size limit");

string cameras = string.Concat(Enumerable.Repeat("🎥", 400_000));
const string literalEscape = """\uD83C\uDFA5 "quoted" """ + "\n\t\0";
string emojiTemplate = JsonSerializer.Serialize(unknown with
{
    Elements = new Dictionary<string, string> { ["value"] = "emoji-placeholder", ["literal"] = literalEscape }
});
byte[] emojiJson = Encoding.UTF8.GetBytes(emojiTemplate.Replace("emoji-placeholder", cameras, StringComparison.Ordinal));
Expect(emojiJson.Length < SceneFile.MaximumSnapshotBytes, "supplementary UTF-8 fits the input limit");
byte[] packedEmoji = SceneFile.Read(emojiJson).Write();
using (var emojiArchive = new ZipArchive(new MemoryStream(packedEmoji), ZipArchiveMode.Read))
    Expect(emojiArchive.GetEntry("scene.json")!.Length < SceneFile.MaximumSnapshotBytes,
        "supplementary UTF-8 snapshot stays compact in the collection wire output");
var emojiRoundTrip = SceneFile.Read(packedEmoji);
Expect(emojiRoundTrip.Snapshot.Elements["value"] == cameras &&
    emojiRoundTrip.Snapshot.Elements["literal"] == literalEscape, "supplementary UTF-8 and escaped literal round-trip");
string escapedBmp = string.Concat(Enumerable.Repeat("\u00A0\u3000\uE000", 250_000));
byte[] bmpJson = Encoding.UTF8.GetBytes(emojiTemplate.Replace("emoji-placeholder", escapedBmp, StringComparison.Ordinal));
Expect(bmpJson.Length < SceneFile.MaximumSnapshotBytes, "escaped BMP scalars fit the input limit as raw UTF-8");
var bmpRoundTrip = SceneFile.Read(SceneFile.Read(bmpJson).Write());
Expect(bmpRoundTrip.Snapshot.Elements["value"] == escapedBmp &&
    bmpRoundTrip.Snapshot.Elements["literal"] == literalEscape, "escaped BMP scalars and JSON control escapes round-trip");

var oversized = new SceneFile(unknown with
{
    Elements = new Dictionary<string, string> { ["value"] = string.Concat(cameras, cameras, cameras) }
});
Reject(() => oversized.Write(), "supplementary UTF-8 over the final size limit");
var localAsset = new SceneFile(logo with
{
    Type = "asset",
    Elements = new Dictionary<string, string> { ["source"] = "file:///C:/path/my%20movie.bin" }
}, new Dictionary<string, byte[]> { ["my movie.bin"] = [0] });
Expect(localAsset.Snapshot.Elements["source"] == "media/my movie.bin", "local file URI is converted to a matching portable resource");
var normalizedAsset = new SceneFile(localAsset.Snapshot with
{
    Elements = new Dictionary<string, string> { ["source"] = "media/re\u0301source.bin" }
}, new Dictionary<string, byte[]> { ["résource.bin"] = [0] });
Expect(normalizedAsset.Snapshot.Elements["source"] == "media/résource.bin", "canonical equivalent filename is resolved");

foreach (var (first, second) in new[] { ("Logo.png", "logo.png"), ("é.bin", "e\u0301.bin"), ("Straße.png", "STRASSE.png"),
    ("ı.bin", "I.bin"), ("ﬁ.bin", "fi.bin"), ("ᾀ.bin", "ἀι.bin") })
    Reject(() => new SceneFile(root, new Dictionary<string, byte[]> { [first] = [], [second] = [] }), "portable case collision");
Reject(() => new SceneFile(root, new Dictionary<string, byte[]> { ["nested/../../unsafe"] = [] }), "unsafe resource name");
Reject(() => SceneFile.Read(MakeZip(standalone, "{\"format\":1,\"version\":1}")), "malformed manifest");
Reject(() => SceneFile.Read(MakeZip(standalone, "{\"format\":\"haishinkit.scene\",\"version\":2}")), "unsupported version");
Reject(() => SceneFile.Read(MakeZip(standalone, null, "media/../unsafe")), "unsafe ZIP path");
Reject(() => SceneFile.Read(encoded[..^1]), "missing complete ZIP directory");
Reject(() => SceneFile.Read(MakeZip(new byte[SceneFile.MaximumSnapshotBytes + 1], null)), "expanded JSON size limit");
var corrupted = (byte[])encoded.Clone();
corrupted[30 + "manifest.json".Length] ^= 1;
Reject(() => SceneFile.Read(corrupted), "CRC error in stored entry");

TestSignalValidation.Run();
CornerRadiusValidation.Run();
CollectionProbe.Run(args is ["--collection-fixture", var collectionDirectory] ? collectionDirectory : null);
RightsValidation.Run(args is ["--rights-fixtures", var directory] ? directory : null);

if (args is [var path])
    File.WriteAllBytes(path, encoded);
Console.WriteLine("Portable scene fixture, round-trip, determinism and invalid input checks passed.");

static byte[] MakeZip(byte[] snapshot, string? manifest, string? resource = null)
{
    using var output = new MemoryStream();
    using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
    {
        Write("scene.json", snapshot);
        if (manifest is not null)
            Write("manifest.json", Encoding.UTF8.GetBytes(manifest));
        if (resource is not null)
            Write(resource, []);

        void Write(string name, byte[] bytes)
        {
            using var entry = archive.CreateEntry(name).Open();
            entry.Write(bytes);
        }
    }
    return output.ToArray();
}

static void Expect(bool condition, string check)
{
    if (!condition)
        throw new InvalidOperationException($"Validation failed: {check}");
}

static void Reject(Action action, string check)
{
    try { action(); }
    catch (InvalidDataException) { return; }
    throw new InvalidOperationException($"Expected the reader or constructor to reject {check}.");
}
