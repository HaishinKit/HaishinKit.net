using System.Buffers.Binary;
using System.Diagnostics;
using HaishinKit.Mixer.Screens;
using HaishinKit.Mixer.Video;

static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidDataException(message);
}

static VideoLayer Sdr(byte y, byte cb = 128, byte cr = 128, VideoLayerFormat format = VideoLayerFormat.Nv12Bt601) =>
    new VideoLayer(new byte[] { y, y, y, y, cb, cr }, 2, 2, 0, 0, 2, 2) { Format = format };

static VideoLayer Hlg(int width, int height, int y, int cb = 512, int cr = 512)
{
    var bytes = new byte[width * height * 3];
    for (int i = 0; i < bytes.Length / 2; i++)
        Put(bytes, i, i < width * height ? y : (i & 1) == 0 ? cb : cr);
    return new VideoLayer(bytes, width, height, 0, 0, width, height) { Format = VideoLayerFormat.P010HlgBt2020 };
}

static void Put(byte[] bytes, int i, int value) =>
    BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(i * 2), (ushort)(value << 6));

static int Code(byte[] bytes, int i)
{
    ushort word = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(i * 2));
    Require((word & 63) == 0, "P010 must use the high ten bits");
    return word >> 6;
}

static byte[] Render(int width, int height, params ReadOnlySpan<VideoLayer> layers)
{
    var bytes = new byte[width * height * 3];
    P010HlgCompositor.Compose(width, height, layers, bytes);
    return bytes;
}

// Expected limited-range Y, Cb, Cr reference codes. Allow one code of rounding for LUTs.
static void Check(string name, int y, int cb, int cr, params VideoLayer[] layers)
{
    var result = Render(2, 2, layers);
    for (int i = 0; i < 6; i++)
    {
        int expected = i < 4 ? y : i == 4 ? cb : cr;
        int actual = Code(result, i);
        Require(Math.Abs(actual - expected) <= 1, $"{name} word {i}: expected {expected}, got {actual}");
    }
}

var black = Sdr(16);
var white = Sdr(235);
var peak = Hlg(2, 2, 940);
Check("empty", 64, 512, 512);
Check("black", 64, 512, 512, black);
// 203 cd/m² SDR white on a 1000 cd/m² HLG display is approximately 75% signal.
Check("SDR white", 721, 512, 512, white);
Check("BT.601 red", 392, 396, 715, Sdr(81, 90, 240));
Check("BT.709 blue", 230, 809, 538, Sdr(32, 240, 118, VideoLayerFormat.Nv12Bt709));
Check("SDR grey", 511, 512, 512, Sdr(126));
Check("sRGB grey", 476, 512, 512, Sdr(126, format: VideoLayerFormat.Nv12SrgbBt601));

var color = Hlg(2, 2, 512, 430, 700);
var source = color.Pixels.ToArray();
Require(Render(2, 2, white, color).AsSpan().SequenceEqual(source), "Opaque HLG passthrough changed bytes");
Check("HLG through compositor", 512, 430, 700, color, white with { Opacity = 0 });
Check("transparent overlay", 512, 430, 700, color, white with { Alpha = new byte[4] });
Check("HLG behind SDR", 871, 512, 512, peak, white with { Opacity = 128 });
Check("SDR behind HLG", 847, 512, 512, black, peak with { Opacity = 128 });
Check("combined alpha and opacity", 504, 512, 512, white with { Alpha = new byte[] { 128, 128, 128, 128 }, Opacity = 128 });
// Only one of four pixels is red. Chroma must be averaged across the entire 2x2 block.
var red = Sdr(81, 90, 240) with { Alpha = new byte[] { 255, 0, 0, 0 } };
var patch = Render(2, 2, red);
Require(Code(patch, 0) == 392 && Code(patch, 1) == 64 && Code(patch, 2) == 64 && Code(patch, 3) == 64 &&
    Code(patch, 4) == 483 && Code(patch, 5) == 563, "Per-pixel mask or chroma averaging failed");
Require(color.Pixels.Span.SequenceEqual(source), "Composition mutated the input");

int[] ramp = [64, 502, 721, 940];
var pixels = peak.Pixels.ToArray();
for (int i = 0; i < ramp.Length; i++) Put(pixels, i, ramp[i]);
var enlarged = Render(4, 4, peak with { Pixels = pixels, DrawWidth = 4, DrawHeight = 4 });
for (int i = 0; i < 16; i++)
    Require(Code(enlarged, i) == ramp[i / 8 * 2 + i % 4 / 2], "Incorrect nearest-neighbour scaling");
var cropped = Render(2, 2, peak with { Pixels = pixels, X = -2, Y = -2, DrawWidth = 4, DrawHeight = 4 });
Require(cropped.AsSpan().SequenceEqual(peak.Pixels.Span), "Negative placement sampled the wrong quadrant");

var wide = Hlg(16, 8, 940);
var frame = new ScreenFrame(wide.Pixels, 16, 8) { Format = wide.Format };
var scene = new Screen([new ScreenObject(Guid.NewGuid(), "HDR", ScreenPlacement.AspectFill(4, 0, 8, 8),
    Video: _ => frame) { CornerRadius = 4 }]);
var rounded = Render(16, 8, scene.VideoAt(0));
Require(Code(rounded, 0) == 64 && Code(rounded, 4) == 64 && Code(rounded, 5) is > 64 and < 940 &&
    Code(rounded, 8) is > 930 and < 940 && Code(rounded, 4 * 16 + 3) == 64 && Code(rounded, 4 * 16 + 8) == 940,
    $"Rounded, centered aspect-fill viewport or edge coverage changed. Luma: {string.Join(",", Enumerable.Range(0, 16).Select(i => Code(rounded, i)))}");

static void Reject(Action run)
{
    try { run(); }
    catch (ArgumentException) { return; }
    catch (OverflowException) { return; }
    throw new InvalidDataException("Invalid composition accepted");
}

var output = new byte[12];
Reject(() => P010HlgCompositor.Compose(2, 2, [], null!));
Reject(() => P010HlgCompositor.Compose(2, 2, [], new byte[11]));
Reject(() => P010HlgCompositor.Compose(1, 4, [], output));
Reject(() => P010HlgCompositor.Compose(int.MaxValue - 1, int.MaxValue - 1, [], output));
Reject(() => P010HlgCompositor.Compose(2, 2, [peak with { Pixels = output }], output));
Reject(() => P010HlgCompositor.Compose(2, 2, [white with { Alpha = output.AsMemory(0, 4) }], output));
foreach (var invalid in new[] { peak with { Pixels = new byte[11] }, white with { Alpha = new byte[3] },
    white with { X = 1 }, white with { DrawWidth = 0 }, white with { Format = (VideoLayerFormat)99 } })
    Reject(() => Render(2, 2, invalid, peak)); // Fast path must still validate obscured layers.

// Exercise row-band boundaries on a frame with an odd number of chroma rows.
var parallel = Render(322, 182, white with { DrawWidth = 322, DrawHeight = 182 });
Require(parallel.AsSpan().SequenceEqual(Hlg(322, 182, 721).Pixels.Span), "Incorrect parallel luma/chroma row coverage");
Console.WriteLine("PASS: P010 HLG levels, color, alpha, layer order, placement, round corners, invalid input and row bands");

if (args.Contains("--benchmark"))
{
    var destination = new byte[1280 * 720 * 3];
    var background = Hlg(1280, 720, 721);
    void Measure(string name, params VideoLayer[] layers)
    {
        for (int i = 0; i < 5; i++) P010HlgCompositor.Compose(1280, 720, layers, destination);
        double[] times = new double[20];
        for (int i = 0; i < times.Length; i++)
        {
            long start = Stopwatch.GetTimestamp();
            P010HlgCompositor.Compose(1280, 720, layers, destination);
            times[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        Array.Sort(times);
        Console.WriteLine($"720p {name}: median {(times[9] + times[10]) / 2:F2} ms, p95 {times[18]:F2} ms (20 frames)");
    }
    Measure("P010 passthrough", background);
    Measure("SDR conversion", white with { DrawWidth = 1280, DrawHeight = 720 });
    Measure("P010 + SDR overlay", background, white with { X = 32, Y = 32, DrawWidth = 320, DrawHeight = 180, Opacity = 192, CornerRadius = 24 });
}
