using HaishinKit.Codecs.VulkanVideo;
using System.Runtime.InteropServices;
using HaishinKit.Mixer.Video;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Mixer.Screens;

// A compute-only device can legitimately report zero video profiles.
var profiles = VulkanVideoEncodeCapabilities.Query(includeMain10: true);
foreach (var profile in profiles)
    Console.WriteLine($"{profile.DeviceName}: {profile.Codec} {profile.BitDepth}-bit");
Console.WriteLine($"Vulkan Video encode profiles: {profiles.Count}");
using var vulkan = new VulkanVideoCompositor();
Console.WriteLine($"Vulkan compute device: {vulkan.DeviceName}");
var cpu = new Nv12Compositor();
var random = new Random(42);
byte[] pixels = new byte[6 * 6 * 3 / 2];
byte[] alpha = new byte[6 * 6];
random.NextBytes(pixels);
random.NextBytes(alpha);
var first = new VideoLayer(pixels, 6, 6, 0, 0, 6, 6);
var overlay = new VideoLayer(pixels, 6, 6, -2, 2, 28, 18, 193, alpha);
Compare(2, 2, []);
Compare(6, 6, [first]);
Compare(66, 34, [first, overlay, first with { X = 66 }, first with { Opacity = 0 }]);
Compare(6, 6, [overlay]);
Compare(6, 6, [first with { CornerRadius = 12 }]);
Compare(66, 34, [first, overlay with { CornerRadius = 7.5 }]);
var cover = new ScreenObject(Guid.NewGuid(), "Cover",
    ScreenPlacement.AspectFill(2, 2, 18, 10),
    Video: _ => new(pixels, 6, 6, alpha)) { CornerRadius = 4 };
Compare(24, 16, new Screen([cover]).VideoAt(0).ToArray());
Compare(2, 2, []);

var mono = new byte[pixels.Length];
vulkan.Compose(6, 6, [first], mono, VulkanVideoEffect.Monochrome);
if (mono.AsSpan(36).ContainsAnyExcept((byte)128))
    throw new InvalidOperationException("Monochrome output has non-neutral chroma.");

using var hlg = VulkanVideoCompositor.CreateHlg();
byte[] p010 = new byte[6 * 6 * 3];
hlg.ComposeHlg(6, 6, [], p010);
var samples = MemoryMarshal.Cast<byte, ushort>(p010);
if (samples[..36].ContainsAnyExcept((ushort)(64 << 6)) ||
    samples[36..].ContainsAnyExcept((ushort)(512 << 6)))
    throw new InvalidOperationException("Expected limited-range P010 black.");
hlg.ComposeHlg(6, 6, [first], p010);
if (!samples[..36].ContainsAnyExcept((ushort)(64 << 6)))
    throw new InvalidOperationException("SDR to HLG produced only black.");
foreach (ushort sample in samples)
    if ((sample & 63) != 0)
        throw new InvalidOperationException("P010 sample is not aligned.");
ushort center = samples[21];
hlg.ComposeHlg(6, 6, [first with { CornerRadius = 3 }], p010);
if (samples[0] != (64 << 6) || samples[21] != center)
    throw new InvalidOperationException("Rounded HLG mask changed the center or left an opaque corner.");
Console.WriteLine("PASS NV12 CPU parity, rounded corners, monochrome, HLG P010");

void Compare(int width, int height, VideoLayer[] layers)
{
    var expected = new byte[width * height * 3 / 2];
    var actual = new byte[expected.Length];
    cpu.Compose(width, height, layers, expected);
    vulkan.Compose(width, height, layers, actual);
    if (!expected.AsSpan().SequenceEqual(actual))
        throw new InvalidOperationException($"NV12 mismatch at {width}x{height} with {layers.Length} layers.");
}
