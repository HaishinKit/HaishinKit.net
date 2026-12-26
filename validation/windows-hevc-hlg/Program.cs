using System.Linq.Expressions;
using System.Reflection;
using HaishinKit.Codecs;
using HaishinKit.Codecs.MediaFoundation;
using HaishinKit.Streaming;

// Exercise the Windows HLG output adapter without loading an MFT or opening a device.
var factory = new MediaFoundationHlgEncoderFactory();
var settings = new VideoEncoderSettings(96, 64, 30, 400000);
if (!factory.Codecs.SequenceEqual([VideoStreamCodec.HevcAnnexB]) ||
    factory.IsAvailable(VideoStreamCodec.HevcAnnexB, settings) != OperatingSystem.IsWindows() ||
    factory.IsAvailable(VideoStreamCodec.H264AnnexB, settings))
    throw new Exception("Unexpected Windows HLG registration.");
Reject(() => factory.Create(VideoStreamCodec.HevcAnnexB, settings with { Width = 95 }));
Reject(() => factory.Create(VideoStreamCodec.HevcAnnexB, settings with { H264Profile = 100 }));

// Same x265 Main10 limited-range 96x64 HLG fixture as validation/linux-hevc-hlg.
byte[] key = Convert.FromBase64String(
    "AAAAAUABDAH//wIgAAADAJAAAAMAAAMAHroCQAAAAAFCAQECIAAAAwCQAAADAAADAB6gMIEE2W6Skwua" +
    "hIkEggAAAwACAAADADwQAAAAAUQBwHGBEgAAAAEoAawa4O/eM/7llf//3L75D8pJUC82CjyE6YPg");
var header = key[..85];
var picture = key[85..];
var delta = Convert.FromBase64String("AAAAAQIB0BleIDVA/tsEk4A=");
var inBand = Adapter(() => throw new Exception("Unnecessary header read."));
CheckKey(inBand(new(key, 42) { DecodeTimestamp = 38 }));
if (inBand(new(delta, 52)) is not { IsKeyFrame: false, Timestamp: 52 })
    throw new Exception("Expected a dependent picture.");
var separate = Adapter(() => null);
if (separate(new(header, 0)) != null) throw new Exception("Header counted as a picture.");
CheckKey(separate(new(picture, 42) { DecodeTimestamp = 38 }));
var outOfBand = Adapter(() => header);
CheckKey(outOfBand(new(picture, 42) { DecodeTimestamp = 38 }));
CheckKey(outOfBand(new(picture, 42) { DecodeTimestamp = 38 }));
Reject(() => Adapter(() => null)(new(picture, 0)));
Reject(() => Adapter(() => header)(new(delta, 0)));
foreach (var (offset, mask) in new[] { (35, 3), (59, 1), (60, 4), (61, 1), (62, 4) })
{
    byte[] changed = key.ToArray();
    changed[offset] ^= (byte)mask;
    Reject(() => Adapter(() => changed[..85])(new(picture, 0)));
    Reject(() => inBand(new(changed, 0)));
}
// Bind to the real internal batch without using reflection on the measured path.
var assembly = typeof(MediaFoundationHlgEncoderFactory).Assembly;
var batchType = assembly.GetType("HaishinKit.Codecs.EncodedPacketBuffer", true)!;
var batch = Activator.CreateInstance(batchType)!;
const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
var clear = batchType.GetMethod("Clear", flags)!.CreateDelegate<Action>(batch);
var add = batchType.GetMethod("Add", flags)!.CreateDelegate<Action<ReadOnlySpan<byte>, long, long?, bool?>>(batch);
var count = batchType.GetMethod("get_Count", flags)!.CreateDelegate<Func<int>>(batch);
var item = batchType.GetMethod("get_Item", flags)!.CreateDelegate<Func<int, StreamSample>>(batch);
var adapter = Adapter(() => null).Target!;
var process = Expression.Lambda<Action>(Expression.Call(Expression.Constant(adapter),
    adapter.GetType().GetMethod("ProcessLast", flags)!, Expression.Constant(batch))).Compile();
void EncodePair()
{
    clear();
    add(header, 0, null, null);
    process();
    if (count() != 0) throw new Exception("Emitted an HEVC header as a picture.");
    add(picture, 42, 38, null);
    process();
    add(delta, 52, null, null);
    process();
    if (count() != 2 || !item(0).IsKeyFrame || item(0).PresentationTime.Ticks != 42 || item(0).DecodeTime?.Ticks != 38 ||
        !item(0).Data.Span.SequenceEqual(key) || item(1).IsKeyFrame || item(1).DecodeTime != null ||
        !item(1).Data.Span.SequenceEqual(delta)) throw new Exception("Bad buffered parameter sets, timestamps or data.");
}
for (int i = 0; i < 512; i++) EncodePair();
long before = GC.GetAllocatedBytesForCurrentThread();
for (int i = 0; i < 4096; i++) EncodePair();
long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
if (allocated != 0) throw new Exception($"Buffered HLG processing allocated {allocated} bytes.");
Console.WriteLine($"PASS: 4096 HLG batches including header-only samples, IRAP and dependent pictures, {allocated} B");
Console.WriteLine("PASS: Windows HEVC HLG parameter sets, IRAP, timestamps, profile and VUI checks");

if (args.Contains("--rtmp")) await HevcHlgLoopback.RunAsync(key);

void CheckKey(EncodedSample? sample)
{
    if (sample is not { IsKeyFrame: true, Timestamp: 42, DecodeTimestamp: 38 } ||
        !sample.Data.AsSpan().SequenceEqual(key))
        throw new Exception("Invalid HEVC keyframe or timestamps.");
}

static void Reject(Action call)
{
    try { call(); }
    catch (Exception error) when (error is NotSupportedException or InvalidDataException) { return; }
    throw new Exception("Accepted an invalid HLG sample or setting.");
}

static Func<EncodedSample, EncodedSample?> Adapter(Func<byte[]?> header)
{
    var type = typeof(MediaFoundationHlgEncoderFactory).Assembly.GetType(
        "HaishinKit.Codecs.MediaFoundation.HevcHlgSamples", true)!;
    return type.GetMethod("Process")!.CreateDelegate<Func<EncodedSample, EncodedSample?>>(
        Activator.CreateInstance(type, header));
}
