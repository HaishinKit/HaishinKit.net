using System.Reflection;
using System.Security.Cryptography;
using HaishinKit.Streaming;
using HaishinKit.Streaming.Rtmp;
using HaishinKit.Streaming.Srt;
using HaishinKit.Streaming.WebRtc;

const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
byte[] header = [0, 0, 0, 1, 0x67, 0x42, 0xe0, 0x1f, 1, 0, 0, 1, 0x68, 12];
byte[] picture = [.. header, 0, 0, 1, 0x65, .. Enumerable.Repeat((byte)0x42, 963)];
var video = new StreamSample(picture, TimeSpan.Zero);
var audio = new StreamSample(new byte[301], TimeSpan.Zero);

// A public packet may outlive the next call to Pack.
var packetizer = new AvcRtmpPacketizer(header);
var initialPacket = packetizer.Pack(picture);
var kept = initialPacket.Frame!;
// Verify the RTMP headers around the shared avcC record and length-prefixed sample.
byte[] avcHeader = [0x17, 0, 0, 0, 0, 1, 0x42, 0xe0, 0x1f, 0xff, 0xe1,
    0, 5, 0x67, 0x42, 0xe0, 0x1f, 1, 1, 0, 2, 0x68, 12];
if (!initialPacket.Configuration.AsSpan().SequenceEqual(avcHeader) ||
    !kept.AsSpan().SequenceEqual((byte[])[0x17, 1, 0, 0, 0, 0, 0, 3, 0xc4, .. picture.AsSpan(header.Length + 3)]))
    throw new IOException("Incorrect RTMP AVC configuration or frame.");
var snapshot = kept.ToArray();
packetizer.Pack(new byte[] { 0, 0, 1, 0x41, 42 });
if (!snapshot.AsSpan().SequenceEqual(kept)) throw new IOException("Retained packet changed.");

using var rtmp = Sender(Stream.Null, header);
Check("RTMP AVC/AAC", i =>
{
    var time = TimeSpan.FromMilliseconds(i * 40);
    if (!rtmp.SendVideoAsync(video with { PresentationTime = time }, default).GetAwaiter().GetResult())
        throw new IOException("AVC frame dropped.");
    rtmp.SendAudioAsync(audio with { PresentationTime = time }, default).GetAwaiter().GetResult();
});

var aac = new AudioStreamFormat(AudioStreamCodec.AacRaw, 48000, 2, new byte[] { 0x11, 0x90 });
var reordered = new StreamPublishFormat(new VideoStreamFormat(VideoStreamCodec.H264AnnexB, 640, 360, 25, header)
    { MaxBFrames = 2 }, aac);
using var timedRtmp = Sender(Stream.Null, header, timed: true);
using var timedSrt = new SrtStreamSession("srt://127.0.0.1:1234");
var srt = typeof(SrtStreamSession);
srt.GetMethod("PrepareFormat", Private)!.Invoke(timedSrt, [reordered]);
var transport = srt.GetField("transportStream", Private)!;
transport.SetValue(timedSrt, Activator.CreateInstance(transport.FieldType, Private, null,
    [(Action<ReadOnlySpan<byte>>)(_ => { }), (Action<CancellationToken>)(_ => { }), reordered], null));

// A cancelled submission cannot consume a slot or poison the clock of the next submission.
var cancelledToken = new CancellationToken(true);
if (!timedSrt.SendAudioAsync(audio, cancelledToken).IsCanceled ||
    !timedSrt.SendVideoAsync(video, cancelledToken).IsCanceled)
    throw new IOException("SRT accepted cancelled samples into its reorder queue.");

static TimeSpan At(int i) => TimeSpan.FromMilliseconds(i * 40);
static int PictureIndex(int i) => i == 0 ? 0 : i % 3 == 1 ? i + 2 : i - 1; // 0, 3, 1, 2, 6, ...
foreach (IStreamSession target in new IStreamSession[] { timedRtmp, timedSrt })
{
    Check($"{target.GetType().Name} inferred B-frame timing", i =>
    {
        // A standalone RTMP parameter set must wait for the next picture, even across audio.
        if (target == timedRtmp && i % 30 == 0)
            target.SendVideoAsync(new(header, At(PictureIndex(i))), default).GetAwaiter().GetResult();
        target.SendAudioAsync(audio with { PresentationTime = At(i) }, default).GetAwaiter().GetResult();
        target.SendVideoAsync(video with { PresentationTime = At(PictureIndex(i)) }, default).GetAwaiter().GetResult();
    });
}

using var explicitRtmp = Sender(Stream.Null, header, timed: true);
Check("RTMP explicit DTS", i =>
{
    explicitRtmp.SendAudioAsync(audio with { PresentationTime = At(i) }, default).GetAwaiter().GetResult();
    explicitRtmp.SendVideoAsync(new(picture, At(PictureIndex(i) + 2), At(i)), default).GetAwaiter().GetResult();
});

// Compare the original data, flags, prefix and inferred timestamps after immediately overwriting input.
var timing = new EncodedMediaTimingBuffer(2, 25);
int soundCount = 0, videoCount = 0;
void VerifyBatch(List<EncodedMediaTimingBuffer.TimedSample> samples)
{
    foreach (var item in samples)
    {
        int index = item.Video ? videoCount++ : soundCount++;
        var sample = item.Sample;
        if (item.Video)
        {
            if (sample.PresentationTime != At(PictureIndex(index) + 2) || sample.DecodeTime != At(index) ||
                sample.IsKeyFrame != (index % 10 == 0) || sample.Data.Length != index % 38 + 2 ||
                sample.Data.Span[0] != 17 || sample.Data.Span[^1] != (byte)index)
                throw new IOException("Corrupt reordered picture.");
        }
        else if (sample.PresentationTime != At(index + 2) || sample.DecodeTime != sample.PresentationTime ||
            sample.EndTrimSamples != index || sample.Data.Length != index % 38 + 1 || sample.Data.Span[0] != (byte)index)
            throw new IOException("Corrupt reordered audio.");
    }
}
var source = new byte[38];
for (int i = 0; i < 301; i++)
{
    Array.Fill(source, (byte)i);
    var bytes = source.AsMemory(0, i % 38 + 1);
    VerifyBatch(timing.Append(new(bytes, At(i)) { EndTrimSamples = i }, false));
    VerifyBatch(timing.Append(new(bytes, At(PictureIndex(i))) { IsKeyFrame = i % 10 == 0 }, true, [17]));
    Array.Clear(source);
}
VerifyBatch(timing.Complete());
if (videoCount != 301 || soundCount != 301 || timing.PendingBytes != 0)
    throw new IOException("Missing final reordered samples.");
timing.Discard();
static void MustReject(Action append)
{
    try { append(); }
    catch (InvalidDataException) { return; }
    throw new IOException("Accepted an invalid reorder operation.");
}
MustReject(() => timing.Append(video, true));
var full = new EncodedMediaTimingBuffer(2, 25);
full.Append(new(new byte[EncodedMediaTimingBuffer.ByteCapacity - 1], default), true, [17]);
MustReject(() => full.Append(audio, false));
full.Discard();
if (full.PendingBytes != 0) throw new IOException("Discard retained pending bytes.");
var tooLong = new EncodedMediaTimingBuffer(2, 25);
tooLong.Append(audio, false);
MustReject(() => tooLong.Append(audio with { PresentationTime = TimeSpan.FromSeconds(3) }, false));
var tooMany = new EncodedMediaTimingBuffer(2, 25);
for (int i = 0; i < 1024; i++) tooMany.Append(new(default, TimeSpan.FromTicks(i)), false);
MustReject(() => tooMany.Append(new(default, TimeSpan.FromTicks(1024)), false));
Console.WriteLine("PASS: reorder ownership, timestamps, drain, discard and capacity.");

using var held = new DelayedWrite();
using var overlapping = Sender(held, header);
var first = overlapping.SendAudioAsync(new(new byte[] { 1, 2 }, default), default);
var next = overlapping.SendAudioAsync(new(new byte[] { 3, 4 }, default), default);
if (first.IsCompleted || next.IsCompleted || !held.Pending.Span.SequenceEqual(new byte[] { 0xaf, 1, 1, 2 }))
    throw new IOException("An overlapping send overwrote the pending RTMP packet.");
held.Resume.SetResult();
await Task.WhenAll(first, next).WaitAsync(TimeSpan.FromSeconds(3));
Console.WriteLine("PASS: overlapping RTMP payloads are independent.");

using var whip = new WhipStreamSession(new Uri("http://127.0.0.1/whip"));
var read = typeof(WhipStreamSession).GetMethod("ReadParameters", Private)!
    .CreateDelegate<Func<ReadOnlyMemory<byte>, bool>>(whip);
Check("WHIP AVC parameter scan", _ =>
{
    if (!read(picture)) throw new IOException("Missing WHIP IDR.");
});

using var blocked = new DelayedWrite();
using var serialized = Sender(blocked, header, timed: true);
await serialized.SendVideoAsync(new(picture, At(0), At(0)), default);
var pending = serialized.SendAudioAsync(new(new byte[] { 1, 2 }, At(0)), default);
var behind = serialized.SendVideoAsync(new(picture, At(1), At(1)), default);
using (var cts = new CancellationTokenSource())
{
    var cancelled = serialized.SendAudioAsync(new(new byte[] { 3, 4 }, At(1)), cts.Token);
    cts.Cancel();
    try { await cancelled; throw new IOException("Expected cancelled timing wait."); }
    catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
}
if (pending.IsCompleted || behind.IsCompleted || !blocked.Pending.Span.SequenceEqual(new byte[] { 0xaf, 1, 1, 2 }))
    throw new IOException("An overlapping timed write overwrote the active batch.");
blocked.Resume.SetResult();
await Task.WhenAll(pending, behind).WaitAsync(TimeSpan.FromSeconds(3));
await serialized.SendAudioAsync(new(new byte[] { 3, 4 }, At(1)), default);
Console.WriteLine("PASS: timed RTMP holds pending data across suspension and cancellation.");

var opus = new AudioStreamFormat(AudioStreamCodec.Opus, 48000, 2,
    (byte[])[.. "OpusHead"u8, 1, 2, 56, 1, 0x80, 0xbb, 0, 0, 0, 0, 0]);
foreach (var sound in new[] { aac, opus })
{
    // Exercise prefix splitting, AUD insertion, Opus lacing, PTS/DTS and periodic tables.
    byte[] extra = [.. header, .. new byte[190]];
    var format = new StreamPublishFormat(new(VideoStreamCodec.H264AnnexB, 640, 360, 25, extra), sound);
    using var output = new MemoryStream();
    bool capture = true;
    var type = typeof(StreamSample).Assembly.GetType("HaishinKit.Containers.MpegTs.TransportStreamWriter")!;
    Action<ReadOnlySpan<byte>> sink = data => { if (capture) output.Write(data); };
    var writer = Activator.CreateInstance(type, Private, null, [sink, (Action<CancellationToken>)(_ => { }), format], null)!;
    var writeVideo = type.GetMethod("WriteVideo")!.CreateDelegate<Func<StreamSample, CancellationToken, bool>>(writer);
    var writeAudio = type.GetMethod("WriteAudio")!.CreateDelegate<Action<StreamSample, CancellationToken>>(writer);
    var flush = type.GetMethod("Flush")!.CreateDelegate<Action<CancellationToken>>(writer);
    byte[] aud = [0, 0, 1, 9, 0xf0, .. picture];
    var soundPacket = audio with { Data = (byte[])[0xf8, .. new byte[510]], EndTrimSamples = 20 };
    void Transmit(int i)
    {
        var time = TimeSpan.FromMilliseconds(i * 40);
        writeVideo(new(i % 2 == 0 ? aud : picture, time + TimeSpan.FromMilliseconds(40), time), default);
        writeAudio(soundPacket with { PresentationTime = time }, default);
    }
    for (int i = 0; i < 5; ++i) Transmit(i);
    flush(default);
    capture = false;
    string hash = Convert.ToHexString(SHA256.HashData(output.ToArray()));
    // Byte-for-byte reference from the pre-optimization MPEG-TS muxer (ea875ce).
    string expected = sound.Codec == AudioStreamCodec.AacRaw
        ? "6B29CDF42B7E101553A11963C3EC54A4AA7220BF18B1C2DF50B8B2B9E73CF3CC"
        : "4F96D83E9B3CAB03A779A4D47B0E2288AD8082F242A8E439A6CB70FEF14C19E7";
    if (hash != expected) throw new IOException($"Unexpected MPEG-TS {sound.Codec} output: {hash}");
    Check($"MPEG-TS AVC/{sound.Codec}", Transmit);
}

static void Check(string name, Action<int> send)
{
    for (int i = 0; i < 256; i++) send(i);
    long before = GC.GetAllocatedBytesForCurrentThread();
    for (int i = 256; i < 1256; i++) send(i);
    long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
    Console.WriteLine($"{name}: {bytes} managed bytes per 1000 synchronous iterations.");
    if (bytes != 0) throw new IOException($"Steady-state allocation in {name}.");
}

// Configure a local, connected chunk writer without any socket I/O or async scheduler noise.
// Reflection runs only during setup, never inside an allocation measurement.
static RtmpStreamSession Sender(Stream wire, byte[] header, bool timed = false)
{
    var session = new RtmpStreamSession("rtmp://127.0.0.1/live/test");
    var type = typeof(RtmpStreamSession);
    var publisher = type.GetField("publisher", Private)!.GetValue(session)!;
    var chunks = typeof(RtmpPublisher).GetField("chunks", Private)!;
    chunks.SetValue(publisher, Activator.CreateInstance(chunks.FieldType, wire, null, null));
    var packetizer = new AvcRtmpPacketizer(header);
    typeof(AvcRtmpPacketizer).GetProperty("RefreshConfiguration", Private)!.SetValue(packetizer, true);
    var video = type.GetField("video", Private)!.GetValue(session)!;
    video.GetType().GetField("Avc")!.SetValue(video, packetizer);
    type.GetField("started", Private)!.SetValue(session, true);
    if (timed)
    {
        var field = type.GetField("timing", Private)!;
        field.SetValue(session, Activator.CreateInstance(field.FieldType, 2, 25, true, true));
        foreach (string key in new[] { "timingInitialized", "timingFailed" })
            type.GetField(key, Private)!.SetValue(session, new TaskCompletionSource());
    }
    return session;
}

sealed class DelayedWrite : MemoryStream
{
    public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public ReadOnlyMemory<byte> Pending { get; private set; }
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
    {
        if (buffer.Length != 4 || !Pending.IsEmpty) return default;
        Pending = buffer;
        return new(Resume.Task);
    }
}
