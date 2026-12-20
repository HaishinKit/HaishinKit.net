using System.Net;
using System.Net.Sockets;
using HaishinKit.Streaming.Rtmp;
using System.Runtime.InteropServices;
using HaishinKit.Codecs;
using HaishinKit.Mixer.Video;
using HaishinKit.Streaming;

// x265 3.5 ultrafast zerolatency, QP 0, 96x64 Main10, VUI 9/18/9, no encoder SEI.
// The flat picture uses 10-bit Y=337 U=481 V=683 to expose lost bits and U/V swaps.
var packet = Convert.FromBase64String(
    "AAAAAUABDAH//wIgAAADAJAAAAMAAAMAHroCQAAAAAFCAQECIAAAAwCQAAADAAADAB6gMIEE2W6Skwua" +
    "hIkEggAAAwACAAADADwQAAAAAUQBwHGBEgAAAAEoAawa4O/eM/7llf//3L75D8pJUC82CjyE6YPg");
IVideoDecoderFactory factory = OperatingSystem.IsMacOS()
    ? VideoToolboxHevcHlgDecoder.Instance : LinuxHevcHlgDecoder.Instance;
if (factory.IsAvailable(VideoStreamCodec.Av1)) throw new Exception("Unexpected AV1 support.");
int count = 0;
using var decoder = factory.Create(VideoStreamCodec.HevcAnnexB, (frame, pts, duration) =>
{
    if (frame.Width != 96 || frame.Height != 64 || frame.Format != VideoLayerFormat.P010HlgBt2020 ||
        pts.Ticks != 123 || duration <= TimeSpan.Zero || frame.Pixels.Length != 96 * 64 * 3)
        throw new Exception("Invalid decoded frame metadata.");
    var samples = MemoryMarshal.Cast<byte, ushort>(frame.Pixels.Span);
    for (int i = 0; i < samples.Length; i++)
    {
        int expected = i < 96 * 64 ? 337 : i % 2 == 0 ? 481 : 683;
        if (samples[i] != expected << 6) throw new Exception($"Incorrect P010 sample at {i}.");
    }
    count++;
});
for (int i = 0; i < 2; i++)
{
    decoder.Push(packet, TimeSpan.FromTicks(123));
    decoder.Drain();
    decoder.Drain();
    decoder.Reset();
}
if (count != 2) throw new Exception("Unexpected frame count.");

if (OperatingSystem.IsMacOS())
{
    var caps = typeof(RtmpInput).GetMethod("GetPlaybackFourCc",
        System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
    var advertised = (string[])caps.Invoke(null, [null, true, false, null])!;
    if (!advertised.Contains("hvc1") || advertised.Any(c => c is "vp08" or "vp09") ||
        advertised.Contains("av01") != (HaishinKit.Codecs.VideoToolbox.VideoToolboxAv1Decoder.IsHardwareSupported ||
            HaishinKit.Codecs.Aom.AomHlgDecoder.Available) ||
        (args.Contains("--without-av1") && HaishinKit.Codecs.Aom.AomHlgDecoder.Available))
        throw new InvalidDataException("Unexpected macOS HLG playback capabilities.");

    using var sdr = VideoCodec.CreateDecoder(VideoStreamCodec.HevcAnnexB,
        (_, _, _) => throw new Exception("Converted HLG to SDR without an explicit conversion."),
        factoryIdentifier: "video-toolbox");
    try
    {
        sdr.Push(packet, TimeSpan.Zero);
        sdr.Drain();
        throw new Exception("SDR video silently accepted HLG.");
    }
    catch (NotSupportedException) { }

    // Reject mislabeled streams before VideoToolbox can convert them to P010.
    void Reject(byte[] input, string label)
    {
        try
        {
            decoder.Push(input, TimeSpan.FromTicks(123));
            decoder.Drain();
            throw new Exception($"Incorrectly accepted {label}.");
        }
        catch (NotSupportedException) { }
        decoder.Reset();
    }
    foreach (var (offset, mask, name) in new[] { (59, 1, "full range"), (60, 4, "BT.709 primaries"), (62, 4, "BT.709 matrix") })
    {
        var modified = packet.ToArray();
        modified[offset] ^= (byte)mask;
        Reject(modified, name);
    }
    // x265 96x64 8-bit Main, VUI 9/18/9.
    Reject(Convert.FromBase64String(
        "AAAAAUABDAH//wFgAAADAJAAAAMAAAMAHpKAkAAAAAFCAQEBYAAAAwCQAAADAAADAB6gMIEFlkqSTK8B" +
        "agQEEggAAAMACAAAAwDIQAAAAAFEAcFytCJAAAABKAGvHYD3czT7bdF6Ljg="), "8-bit HEVC Main");
    Console.WriteLine("PASS: macOS HLG capabilities, SDR separation, range, primaries, matrix and bit depth");
}

var rtmpPicture = args.Contains("--x265") ? CheckX265(factory) : packet;
if (args.Contains("--rtmp")) await CheckRtmp(rtmpPicture);

foreach (int transfer in new[] { 16, 2 }) // PQ, unspecified
{
    packet[61] = (byte)(0x80 | transfer >> 1); // transfer_characteristics begins one bit into byte 61
    try
    {
        decoder.Push(packet, TimeSpan.FromTicks(123));
        decoder.Drain();
        throw new Exception($"Incorrectly accepted transfer {transfer}.");
    }
    catch (NotSupportedException) { }
    decoder.Reset();
}
Console.WriteLine("HEVC HLG P010 playback passed.");

// Supply a fresh, independently decodable IDR to the existing RTMP loopback.
static byte[] CheckX265(IVideoDecoderFactory decoderFactory)
{
    const int size = 96 * 64;
    const long period = TimeSpan.TicksPerSecond / 30;
    const VideoStreamCodec codec = VideoStreamCodec.HevcAnnexB;
    using var encoder = new LinuxHevcHlgEncoderFactory().Create(codec, new(96, 64, 30, 500_000));
    var pixels = new ushort[size * 3 / 2];
    for (int i = 0; i < pixels.Length; i++)
        pixels[i] = (ushort)((i < size ? 309 : i % 2 == 0 ? 421 : 703) << 6);
    var input = MemoryMarshal.AsBytes(pixels.AsSpan());
    using (var intra = new LinuxHevcHlgEncoderFactory().Create(codec, new(96, 64, 30, 500_000) { GopSize = 1 }))
    {
        for (int i = 0; i < 3; i++)
        {
            var frame = intra.Encode(input, i * period, period).Single();
            int sps = frame.Data.AsSpan().IndexOf(new byte[] { 0, 0, 1, 0x42, 1 });
            if (frame.IsKeyFrame != true || sps < 0 || (frame.Data[sps + 6] & 31) != 2)
                throw new IOException("GOP 1 must produce Main10 keyframes.");
        }
        Console.WriteLine("PASS: all-intra x265 HLG uses Main10.");
    }
    if (encoder.Encode(input, 0, period).Single().IsKeyFrame != true ||
        encoder.SetTargetBitrate(600_000) != 600_000)
        throw new IOException("Missing initial HEVC keyframe or failed bitrate update.");
    encoder.RequestKeyFrame();
    var idr = encoder.Encode(input, period, period).Single();
    if (idr.IsKeyFrame != true || idr.Timestamp != period || encoder.Drain().Count != 0)
        throw new IOException("Expected a forced HEVC keyframe without reordering.");

    bool decoded = false;
    using var check = decoderFactory.Create(codec, (frame, _, _) =>
    {
        var output = MemoryMarshal.Cast<byte, ushort>(frame.Pixels.Span);
        if (frame.Format != VideoLayerFormat.P010HlgBt2020 || output.Length != pixels.Length)
            throw new IOException("Expected P010 HLG output.");
        for (int i = 0; i < pixels.Length; i++)
            if (Math.Abs(output[i] - pixels[i]) > (4 << 6))
                throw new IOException($"Unexpected x265 luma or chroma at {i}.");
        decoded = true;
    });
    check.Push(idr.Data, TimeSpan.Zero);
    check.Drain();
    if (!decoded) throw new IOException("No independently decodable HEVC keyframe.");
    Console.WriteLine("PASS: x265 Main10 HLG P010, bitrate change and standalone forced IDR.");
    return idr.Data;
}

static async Task CheckRtmp(byte[] picture)
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var token = timeout.Token;
    int port;
    using (var socket = new TcpListener(IPAddress.Loopback, 0))
    {
        socket.Start();
        port = ((IPEndPoint)socket.LocalEndpoint).Port;
    }
    // x265 Main10 with bframes=3. The last pictures can be buffered when the next
    // SequenceStart switches to the zero-latency SPS without a SequenceEnd.
    byte[] buffered = Convert.FromBase64String(
        "AAAAAUABDAH//wIgAAADAJAAAAMAAAMAHpWUCQAAAAFCAQECIAAAAwCQAAADAAADAB6gMIEE2WVlSkwu" +
        "ahIkEggAAAMACAAAAwDwQAAAAAFEAcBxgRIAAAEoAawa4O/eM/7llf//3L75D8pJUC82CjyE6YPg");
    byte[][] reordered = [buffered, Convert.FromBase64String("AAAAAQIB0BleIDVA/tsEk4A="),
        Convert.FromBase64String("AAAAAQIB4ESXggNU/UUcdA=="), Convert.FromBase64String("AAAAAQAB4CT/6JAa4P1FHHQ=")];
    int[] order = [0, 3, 2, 1];
    var observer = new Observer();
    await using var input = new RtmpInput { HlgPlayback = true, PlaybackObserver = observer };
    if (!input.ProbeHlgHevcDecoder()) throw new IOException("HEVC HLG probe failed.");
    input.Listen(port);
    while (input.State == RtmpInputState.Connecting) await Task.Delay(10, token);
    using var session = new RtmpStreamSession($"rtmp://127.0.0.1:{port}/live/hlg");
    using var audio = AudioCodec.CreateEncoder(AudioStreamCodec.Opus, new(48000, 2, 96000));
    await session.PublishAsync(new(new(VideoStreamCodec.HevcAnnexB, 96, 64, 30, default), audio.GetStreamFormat()), token);
    short[] silence = new short[audio.SamplesPerFrame * 2];
    for (int i = 0, sent = 0; i < 90; i++)
    {
        var data = i < reordered.Length ? reordered[i] : picture;
        int pts = i < order.Length ? order[i] : i;
        await session.SendVideoAsync(new(data, TimeSpan.FromSeconds(pts / 30d), TimeSpan.FromSeconds(i / 30d))
            { IsKeyFrame = i == 0 || i >= reordered.Length }, token);
        while (sent <= i * 1600)
        {
            await session.SendAudioAsync(new(audio.Encode(silence), TimeSpan.FromSeconds(sent / 48000d)), token);
            sent += audio.SamplesPerFrame;
        }
        await Task.Delay(33, token);
        input.GetAudio(i * 1600L, 1600);
        if (observer.Times.Count < 5 || input.GetVideo() is not { } frame) continue;
        if (frame.Format != VideoLayerFormat.P010HlgBt2020 || frame.Width != 96 || frame.Height != 64)
            throw new InvalidDataException("Unexpected HEVC loopback frame.");
        if (!observer.Times.Take(5).SequenceEqual(new long[] { 0, 33, 66, 100, 133 }))
            throw new IOException($"Unexpected HEVC timestamps at configuration change: {string.Join(",", observer.Times)}");
        Console.WriteLine("HEVC HLG Enhanced RTMP loopback passed.");
        return;
    }
    throw new IOException($"No HEVC picture received ({input.State}).");
}

sealed class Observer : IStreamPlaybackObserver
{
    public System.Collections.Concurrent.ConcurrentQueue<long> Times { get; } = new();
    public void OnVideoFrame(TimeSpan pts) => Times.Enqueue((long)pts.TotalMilliseconds);
    public void OnInputStreamStarted() { }
    public void OnDecoderAudioBuffer(TimeSpan pts, ReadOnlySpan<short> samples, PlaybackPcmFormat format) { }
    public void OnAudioBuffer(TimeSpan pts, ReadOnlySpan<short> samples, int sampleRate, int outputChannels) { }
}
