using HaishinKit.Codecs;
using HaishinKit.Streaming;

const int width = 160, height = 96, area = width * height;
var settings = new VideoEncoderSettings(width, height, 30, 500_000) { GopSize = 15 };
const VideoStreamCodec codec = VideoStreamCodec.H264AnnexB;
Expect<NotSupportedException>(() => VideoCodec.CreateEncoder(codec, settings with { H264Profile = 110 }));
Expect<NotSupportedException>(() => VideoCodec.CreateEncoder(codec, settings with { H264Level = 99 }));
Expect<NotSupportedException>(() => VideoCodec.CreateEncoder(codec, settings with { FrameRate = 61 }));
Validate(settings);
Validate(settings with { FrameRate = 60, H264Profile = 66, GopSize = null });
if (args.Contains("--legacy"))
{
    Expect<NotSupportedException>(() => VideoCodec.CreateEncoder(codec, settings with { H264Level = 31 }));
    Expect<NotSupportedException>(() => VideoCodec.CreateEncoder(codec, settings with { H264Profile = 77 }));
    Expect<NotSupportedException>(() => VideoCodec.CreateEncoder(codec, settings with { H264Profile = 100, FrameRate = 60 }));
    Expect<NotSupportedException>(() => VideoCodec.CreateEncoder(codec, settings with { FrameRate = 50 }));
    return;
}
foreach (int profile in new[] { 66, 77, 100 })
{
    Validate(settings with { H264Profile = profile, H264Level = 32 });
    foreach (int fps in new[] { 30, 31, 50, 59, 60 })
        Validate(settings with { H264Profile = profile, FrameRate = fps, GopSize = fps == 59 ? null : 15 });

    // 1080p60 needs level 4.2 or higher. A half-speed codec clock could signal level 4.0.
    using var fullHd = VideoCodec.CreateEncoder(codec, new(1920, 1080, 60, 6_000_000) { H264Profile = profile });
    var header = fullHd.ReadSequenceHeader() ?? throw new Exception("Missing 1080p60 sequence header.");
    int sps = FindNal(header, 7);
    Check(Profile(header) == profile && header.Length > sps + 3 && header[sps + 3] >= 42, "1080p60 profile or level");
}

static void Validate(VideoEncoderSettings settings)
{
    int expectedProfile = settings.H264Profile ?? 66;
    using var encoder = VideoCodec.CreateEncoder(codec, settings);
    using var another = VideoCodec.CreateEncoder(codec, settings, factoryIdentifier: "openh264");
    Expect<NotSupportedException>(() => VideoCodec.CreateEncoder(codec, settings with { Width = 159 }));
    Expect<ArgumentException>(() => encoder.Encode(new byte[area], 0, 1));
    Expect<ArgumentOutOfRangeException>(() => encoder.SetTargetBitrate(0));

    var header = encoder.ReadSequenceHeader() ?? throw new Exception("No sequence header.");
    Check(Profile(header) == expectedProfile && HasNal(header, 8), "Incorrect Annex B SPS profile or missing PPS");
    if (settings.H264Level is { } level)
        Check(header[FindNal(header, 7) + 3] == level, "Incorrect AVC level in SPS");
    var picture = new byte[area * 3 / 2];
    picture.AsSpan(0, area).Fill(80);
    for (int i = area; i < picture.Length; i += 2)
    {
        picture[i] = 90;
        picture[i + 1] = 180;
    }

    var decoded = new List<long>();
    using var decoder = VideoCodec.CreateDecoder(codec, (frame, pts, _) =>
    {
        var px = frame.Pixels.Span;
        Check(frame.Width == width && frame.Height == height, "Decoded size");
        Check(Math.Abs(px[area / 2] - 80) < 10 && Math.Abs(px[area] - 90) < 10 &&
            Math.Abs(px[area + 1] - 180) < 10, "NV12 luma/chroma");
        decoded.Add(pts.Ticks);
    });
    var sent = new List<long>();
    byte[]? first = null, saved = null, dependent = null;
    int lastKey = -1;
    int fps = settings.FrameRate, gop = (int)(settings.GopSize ?? (uint)(fps * 2));
    for (int i = 0; i < Math.Max(48, gop + 12); i++)
    {
        long pts = 12345 + i * TimeSpan.TicksPerSecond / fps;
        if (i == 6) encoder.RequestKeyFrame();
        if (i == 20) Check(encoder.SetTargetBitrate(350_000) == 350_000, "Target bitrate");
        picture.AsSpan(0, width).Fill((byte)(80 + i));
        var sample = encoder.Encode(picture, pts, TimeSpan.TicksPerSecond / fps).Single();
        Check(sample.Timestamp == pts && sample.DecodeTimestamp == pts, "Timestamps");
        Check(sample.IsKeyFrame == HasNal(sample.Data, 5), "Keyframe metadata");
        if (i is 0 or 6) Check(sample.IsKeyFrame == true, "Expected IDR");
        if (sample.IsKeyFrame == true)
        {
            Check(Profile(sample.Data) == expectedProfile && HasNal(sample.Data, 8), "Missing or incorrect in-band SPS/PPS");
            lastKey = i;
        }
        else dependent ??= sample.Data;
        Check(i - lastKey < gop, "GOP limit");
        first ??= sample.Data;
        saved ??= first.ToArray();
        sent.Add(pts);
        decoder.Push(sample.Data, TimeSpan.FromTicks(pts));
    }
    Check(first!.SequenceEqual(saved!), "Sample ownership");
    Check(encoder.Drain().Count == 0, "No delayed frames expected");
    decoder.Drain();
    Check(decoded.SequenceEqual(sent), "Decoded timing and count");
    ValidateDecoder(first!, dependent ?? throw new Exception("No dependent picture."));
    Expect<InvalidOperationException>(() => encoder.Encode(picture, 0, 1));
    Check(another.Encode(picture, 0, 1).Single().IsKeyFrame == true, "Independent encoder");
    another.Dispose();
    Expect<ObjectDisposedException>(() => another.Drain());
    Console.WriteLine($"OpenH264 profile {expectedProfile}, {fps} fps: {decoded.Count} frames, NV12, timestamps, GOP, forced IDR, bitrate and lifecycle passed.");
}

static void ValidateDecoder(byte[] keyFrame, byte[] dependent)
{
    // Bypass both automatic hardware selection and VideoCodec's own disposal guard.
    var frames = new List<(long Pts, long Duration)>();
    using var decoder = new VideoCodecRegistry().CreateDecoder(codec, (_, pts, duration) =>
        frames.Add((pts.Ticks, duration.Ticks)), "openh264");
    decoder.Drain();
    decoder.Drain();
    Expect<InvalidOperationException>(() => decoder.Push(keyFrame, TimeSpan.Zero));

    decoder.Reset();
    decoder.Push(keyFrame, TimeSpan.Zero);
    decoder.Push(dependent, TimeSpan.FromMilliseconds(40));
    decoder.Drain();
    decoder.Drain();
    Expect<InvalidOperationException>(() => decoder.Push(dependent, TimeSpan.Zero));

    // Resume at an IDR without in-band SPS/PPS, with fresh duration history.
    decoder.Reset();
    decoder.Push(dependent, TimeSpan.FromMilliseconds(60));
    decoder.Push(keyFrame.AsSpan(FindNal(keyFrame, 5) - 3), TimeSpan.FromMilliseconds(80));
    decoder.Drain();
    Check(frames.SequenceEqual([(0L, 333_333L), (400_000L, 400_000L), (800_000L, 333_333L)]),
        "Explicit OpenH264 drain, IDR recovery and frame duration");

    decoder.Dispose();
    decoder.Dispose();
    Expect<ObjectDisposedException>(() => decoder.Push(keyFrame, TimeSpan.Zero));
    Expect<ObjectDisposedException>(decoder.Drain);
    Expect<ObjectDisposedException>(decoder.Reset);
}

static int Profile(byte[] bytes)
{
    int sps = FindNal(bytes, 7);
    return sps >= 0 && sps + 1 < bytes.Length ? bytes[sps + 1] : -1;
}

static bool HasNal(byte[] bytes, int type) => FindNal(bytes, type) >= 0;

static int FindNal(byte[] bytes, int type)
{
    for (int i = 0; i + 3 < bytes.Length; i++)
        if (bytes[i] == 0 && bytes[i+1] == 0 && bytes[i+2] == 1 && (bytes[i+3] & 31) == type)
            return i + 3;
    return -1;
}

static void Check(bool condition, string label)
{
    if (!condition) throw new InvalidOperationException(label);
}

static void Expect<T>(Action action) where T : Exception
{
    try { action(); }
    catch (T error) when (error.GetType() == typeof(T)) { return; }
    throw new InvalidOperationException($"Expected {typeof(T).Name}.");
}
