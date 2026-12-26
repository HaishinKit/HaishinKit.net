using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using HaishinKit.Codecs;
using HaishinKit.Mixer;
using HaishinKit.Mixer.Audio;
using HaishinKit.Mixer.Video;
using HaishinKit.Streaming;
using HaishinKit.Streaming.Rtmp;

if (args is not ["--timed-srt"]) CheckTagRestoration();
if (args is ["--tags-only"]) return;

// Allow for the Media Foundation pipeline delay and the 300 ms playback buffer
// before checking live output. Keep the audio and video fixtures the same length.
const int FixtureFrames = 64;
const int SamplesPerVideoFrame = 48_000 / 25;
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
var token = timeout.Token;
var main = Pictures(0, 160, 96);
var camera = Pictures(7, 128, 80);
var rendition = Pictures(23, 96, 64);
var original = Tone(0, 440, AudioStreamCodec.Opus);
var translation = Tone(7, 880, AudioStreamCodec.AacRaw);
var single = new StreamPublishFormat(main.Format, original.Format);
var multi = single with
{
    AdditionalVideoTracks = [new(7, camera.Format, 300_000), new(23, rendition.Format, 150_000, SimulcastOf: 0)],
    AdditionalAudioTracks = [new(7, translation.Format, 128_000, "jpn")]
};
if (args is ["--timed-srt"])
{
    await using var input = new HaishinKit.Streaming.Srt.SrtListener();
    input.Start(IPAddress.Loopback, 0);
    while (input.Endpoint == null) await Task.Delay(10, token);
    await CheckTimedStatistics($"srt://127.0.0.1:{input.Endpoint.Port}", false);
    return;
}
await using (var input = StreamSessionFactory.CreateRtmpListenerSession(0))
{
    await input.ConnectAsync(token);
    await CheckTimedStatistics($"rtmp://127.0.0.1:{input.LocalEndpoint!.Port}/live/timed", true);
}
await CheckRefusals();
await CheckWire(args.ElementAtOrDefault(0));
await CheckGrouped();
if (args.Length == 2) await CheckFixture(args[1]);
await Loopback(single, 0, 0, false);
await Loopback(multi, 0, 0, true);
await Loopback(multi, 7, 7, false);
await Loopback(multi, 23, 7, true);
await CheckMixer();

async Task CheckTimedStatistics(string destination, bool rtmp)
{
    var format = single with { Video = single.Video with { MaxBFrames = 2 } };
    await using var sender = StreamSessionFactory.CreatePublishingSession(destination, format);
    await sender.ConnectAsync(token);
    if (rtmp)
        await sender.SendVideoAsync(new StreamSample(new byte[] { 0, 0, 1, 9, 0x10 }, default), token);
    long bytes = 0;
    bool started = false;
    for (int i = 0; i < 12; i++)
    {
        await sender.SendAudioAsync(original.Packets[2 * i].Sample, token);
        await sender.SendAudioAsync(original.Packets[2 * i + 1].Sample, token);
        var packet = main.Packets[i].Sample with { NanosecondRemainder = 0 };
        started = await sender.SendVideoAsync(packet, token);
        bytes += packet.Data.Length;
        var track = sender.GetTrackStatistics().Single(t => t.IsVideo);
        if (track.Units != i + 1 || track.Dropped != 0 || track.Bytes != bytes || (i < 3 && started))
            throw new IOException($"Incorrect reorder statistics at frame {i}: {track}");
    }
    if (!started) throw new IOException("No reordered output.");
    await sender.CloseAsync(token);
    Console.WriteLine("PASS reordered video input statistics and start status");
}

async Task CheckRefusals()
{
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    using var sender = new RtmpStreamSession($"rtmp://{listener.LocalEndpoint}/live/test");
    await Reject<NotSupportedException>(() => sender.PublishAsync(multi with
        { Video = main.Format with { MaxBFrames = 2 } }, token));
    await Reject<NotSupportedException>(() => sender.PublishAsync(multi with
        { AdditionalAudioTracks = [new(1, translation.Format with { DecoderConfiguration = default })] }, token));
    var pending = sender.PublishAsync(multi, token);
    using var client = await listener.AcceptTcpClientAsync(token);
    await Accept(client, new() { ["capsEx"] = 12d });
    await Reject<NotSupportedException>(() => pending);
    // The legacy bits for AVC/AAC are on, but each response omits one required enhanced codec.
    foreach (string missing in new[] { "avc1", "mp4a" })
    {
        using var other = new RtmpStreamSession($"rtmp://{listener.LocalEndpoint}/live/test");
        var publishing = other.PublishAsync(multi, token);
        using var peer = await listener.AcceptTcpClientAsync(token);
        var capability = new Dictionary<string, object?>
        {
            ["capsEx"] = 2d, ["videoCodecs"] = 128d, ["audioCodecs"] = 1024d,
            ["fourCcList"] = new[] { "avc1", "mp4a", "Opus" },
            [missing == "avc1" ? "videoFourCcInfoMap" : "audioFourCcInfoMap"] =
                new Dictionary<string, object?> { [missing == "avc1" ? "hvc1" : "Opus"] = 1d }
        };
        await Accept(peer, capability);
        await Reject<NotSupportedException>(() => publishing.WaitAsync(TimeSpan.FromSeconds(3), token));
    }
    Console.WriteLine("PASS unsupported peer, legacy-only AVC/AAC, B-frame timing and missing audio configuration.");
}

async Task<RtmpChunks> Accept(TcpClient client, Dictionary<string, object?> capabilities)
{
    var socket = client.GetStream();
    byte[] hello = new byte[1537], response = new byte[3073];
    await socket.ReadExactlyAsync(hello, token);
    response[0] = 3;
    hello.AsSpan(1).CopyTo(response.AsSpan(1537));
    await socket.WriteAsync(response, token);
    await socket.ReadExactlyAsync(hello.AsMemory(0, 1536), token);
    var chunks = new RtmpChunks(socket);
    var connect = RtmpAmf0.Decode((await chunks.ReadAsync(token)).Payload);
    if (connect[2] is not Dictionary<string, object?> fields || fields["capsEx"] is not double caps ||
        ((int)caps & 2) == 0 || fields["fourCcList"] is not IReadOnlyList<object?> codecs ||
        !codecs.Contains("mp4a") || !codecs.Contains("Opus") || !codecs.Contains("avc1"))
        throw new InvalidDataException("Missing multitrack capabilities or FourCCs.");
    await chunks.WriteAsync(3, 20, 0, 0, RtmpAmf0.Encode("_result", 1d, null, capabilities), token);
    return chunks;
}

async Task CheckWire(string? path)
{
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    using var sender = new RtmpStreamSession($"rtmp://{listener.LocalEndpoint}/live/test");
    var opening = sender.PublishAsync(multi, token);
    using var client = await listener.AcceptTcpClientAsync(token);
    // Deliberately omit timestamp extensions to check plain OneTrack tags.
    var chunks = await Accept(client, new() { ["capsEx"] = 2d, ["fourCcList"] = new[] { "avc1", "Opus", "mp4a" } });
    var resize = await chunks.ReadAsync(token);
    chunks.SetReceiveSize(BinaryPrimitives.ReadUInt32BigEndian(resize.Payload));
    if (RtmpAmf0.Decode((await chunks.ReadAsync(token)).Payload)[0] is not "createStream") throw new InvalidDataException();
    await chunks.WriteAsync(3, 20, 0, 0, RtmpAmf0.Encode("_result", 2d, null, 1d), token);
    if (RtmpAmf0.Decode((await chunks.ReadAsync(token)).Payload)[0] is not "publish") throw new InvalidDataException();
    var status = new Dictionary<string, object?> { ["code"] = "NetStream.Publish.Start" };
    await chunks.WriteAsync(3, 20, 1, 0, RtmpAmf0.Encode("onStatus", 0d, null, status), token);
    await opening;
    if (RtmpAmf0.Decode((await chunks.ReadAsync(token)).Payload) is not
        ["@setDataFrame", "onMetaData", Dictionary<string, object?> metadata] ||
        metadata["videoTrackIdInfoMap"] is not Dictionary<string, object?> videos ||
        videos["23"] is not Dictionary<string, object?> layer || layer["width"] is not 96d ||
        metadata["audioTrackIdInfoMap"] is not Dictionary<string, object?> audios ||
        audios["7"] is not Dictionary<string, object?> sound || sound["language"] is not "jpn")
        throw new InvalidDataException("Incorrect track metadata.");

    using var output = path == null ? null : File.Open(path, FileMode.CreateNew);
    output?.Write("FLV\x01\x05\0\0\0\x09\0\0\0\0"u8);
    var seen = new HashSet<(byte, byte, byte)>();
    var sending = Send();
    while (true)
    {
        var tag = await chunks.ReadAsync(token);
        if (tag.Type == 20) break;
        byte[] data = tag.Payload;
        if (tag.Type is not (8 or 9) || data.Length < 7 || data[1] > 1 ||
            (tag.Type == 9 ? (data[0] & 0x8f) != 0x86 : data[0] != 0x95))
            throw new InvalidDataException("Expected an Enhanced RTMP OneTrack packet.");
        seen.Add((tag.Type, data[6], data[1]));
        if (output == null) continue;
        byte[] header = new byte[11], footer = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(0), (uint)(tag.Type << 24 | data.Length));
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4), tag.Timestamp << 8 | tag.Timestamp >> 24);
        BinaryPrimitives.WriteInt32BigEndian(footer, data.Length + 11);
        output.Write(header);
        output.Write(data);
        output.Write(footer);
    }
    await sending;
    foreach (var (kind, id) in new (byte, byte)[] { (9, 0), (9, 7), (9, 23), (8, 0), (8, 7) })
        if (!seen.Contains((kind, id, 0)) || !seen.Contains((kind, id, 1)))
            throw new InvalidDataException($"Missing sequence header or media for {kind}/{id}.");
    Console.WriteLine("PASS plain OneTrack headers, track metadata and per-track sequence headers.");

    async Task Send()
    {
        foreach (var (picture, sample) in main.Packets.Concat(original.Packets).Concat(camera.Packets)
            .Concat(rendition.Packets).Concat(translation.Packets).OrderBy(p => p.Sample.PresentationTime))
        {
            if (picture) await sender.SendVideoAsync(sample, token);
            else await sender.SendAudioAsync(sample, token);
        }
        await sender.CloseAsync(token);
    }
}

async Task CheckGrouped()
{
    await using var input = StreamSessionFactory.CreateRtmpListenerSession(0, new StreamTrackSelection(7, 7));
    var observer = new Observer();
    input.PlaybackObserver = observer;
    await input.ConnectAsync(token);
    using var sender = new RtmpPublisher($"rtmp://127.0.0.1:{input.LocalEndpoint!.Port}/live/test");
    await sender.ConnectAsync(token);
    // Unknown untagged and ID 0 codecs must not touch the selected decoder.
    await sender.SendMediaAsync(8, 0, new byte[] { 0x31, 0 }, token);
    foreach (var data in new[] { translation.Format.DecoderConfiguration.ToArray() }
        .Concat(translation.Packets.Select(p => p.Sample.Data.ToArray())).Select((bytes, i) => (bytes, i)))
    {
        int size = data.bytes.Length;
        byte packet = (byte)(data.i == 0 ? 0 : 1);
        byte[] tag = data.i % 2 == 0
            ? [0x95, (byte)(0x20 | packet), .. "xxxx"u8, 0, 0, 0, 1, 255, .. "mp4a"u8, 7,
               0, (byte)(size >> 8), (byte)size, .. data.bytes]
            : [0x95, (byte)(0x10 | packet), .. "mp4a"u8, 0, 0, 0, 1, 255, 7,
               0, (byte)(size >> 8), (byte)size, .. data.bytes];
        await sender.SendMediaAsync(8, (uint)(data.i * 21), tag, token);
    }
    while (observer.Frequency() == 0) await Task.Delay(10, token);
    if (Math.Abs(observer.Frequency() - 880) > 20) throw new InvalidDataException("Grouped audio leaked.");
    Console.WriteLine("PASS ManyTracks and ManyTracksManyCodecs with ignored and selected audio.");
}

async Task CheckFixture(string path)
{
    await using var input = StreamSessionFactory.CreateRtmpListenerSession(0, new StreamTrackSelection(1, 1));
    var observer = new Observer();
    input.PlaybackObserver = observer;
    await input.ConnectAsync(token);
    using var sender = new RtmpPublisher($"rtmp://127.0.0.1:{input.LocalEndpoint!.Port}/live/test");
    await sender.ConnectAsync(token);
    using var source = File.OpenRead(path);
    source.Position = 13;
    byte[] header = new byte[11];
    bool picture = false;
    while (source.Position < source.Length)
    {
        source.ReadExactly(header);
        int length = RtmpChunks.Read24(header.AsSpan(1));
        uint stamp = (uint)RtmpChunks.Read24(header.AsSpan(4)) | (uint)header[7] << 24;
        byte[] tag = new byte[length];
        source.ReadExactly(tag);
        source.Position += 4;
        if (header[0] is not (8 or 9)) continue;
        await sender.SendMediaAsync(header[0], stamp, tag, token);
        if (header[0] == 9)
        {
            await Task.Delay(15, token);
            picture |= input.GetVideo()?.Width == 128;
        }
    }
    if (!picture || observer.Images < 10 || Math.Abs(observer.Frequency() - 880) > 20)
        throw new InvalidDataException("External FLV fixture did not decode the second pair.");
    Console.WriteLine($"PASS external FLV tags, 128px, {observer.Frequency():F1} Hz.");
}

async Task CheckMixer()
{
    await using var input = StreamSessionFactory.CreateRtmpListenerSession(0, new StreamTrackSelection(3, 8));
    var observer = new Observer();
    input.PlaybackObserver = observer;
    await input.ConnectAsync(token);
    await using var connection = new RtmpConnection();
    await connection.ConnectAsync(new Uri($"rtmp://127.0.0.1:{input.LocalEndpoint!.Port}/live"), token);
    await using var stream = connection.CreateStream();
    stream.VideoSettings = new() { FrameRate = 25, VideoRenditions = [new(3, 200_000)] };
    stream.AudioSettings = new() { Codec = AudioStreamCodec.Opus, AudioChannelTracks = [new(8, 1, 64_000)] };
    var mixer = new MediaMixer(320, 192, null, new MixerAudioFormat(48_000, 2));
    mixer.AddOutput(stream);
    await stream.PublishAsync("mixer", token);
    byte[] picture = new byte[mixer.VideoFrameBytes], destination = new byte[mixer.VideoFrameBytes];
    Array.Fill(picture, (byte)128);
    VideoLayer[] layers = [new(picture, 320, 192, 0, 0, 320, 192)];
    short[] tone = new short[SamplesPerVideoFrame * 2], mixed = new short[tone.Length];
    AudioTrack[] tracks = [new(tone, 2)];
    bool seen = false;
    for (int frame = 0; frame < FixtureFrames; frame++)
    {
        if (stream.Completion.IsCompleted) await stream.Completion;
        for (int i = 0; i < SamplesPerVideoFrame; i++)
            for (int c = 0; c < 2; c++)
                tone[i * 2 + c] = (short)(8000 * Math.Sin(2 * Math.PI * (c + 1) * 440 * (frame * SamplesPerVideoFrame + i) / 48000));
        var pts = TimeSpan.FromMilliseconds(frame * 40);
        mixer.MixVideo(layers, destination, pts);
        mixer.MixAudio(tracks, mixed, pts);
        await Task.Delay(40, token);
        seen |= input.GetVideo() is { Width: 160, Height: 96 };
    }
    if (!seen || Math.Abs(observer.Frequency() - 880) > 20)
        throw new InvalidDataException($"Mixer rendition={seen}, tone={observer.Frequency()}.");
    await stream.CloseAsync(token);
    mixer.RemoveOutput(stream);
    Console.WriteLine("PASS mixer rendition and right-channel soundtrack.");
}

async Task Loopback(StreamPublishFormat format, byte videoId, byte audioId, bool shared)
{
    int port;
    using (var listener = new TcpListener(IPAddress.Loopback, 0))
    {
        listener.Start();
        port = ((IPEndPoint)listener.LocalEndpoint).Port;
    }
    var observer = new Observer();
    await using var input = new RtmpInput { VideoTrackId = videoId, AudioTrackId = audioId, PlaybackObserver = observer };
    int badStamp = 0, videoStamps = 0, audioStamps = 0;
    input.TimestampReceived += (_, stamp) =>
    {
        if (stamp.NanosecondOffset != 1 + (stamp.IsVideo ? videoId : audioId))
            Interlocked.Increment(ref badStamp);
        if (stamp.IsVideo) Interlocked.Increment(ref videoStamps);
        else Interlocked.Increment(ref audioStamps);
    };
    input.Listen(port);
    while (input.State == RtmpInputState.Connecting) await Task.Delay(5, token);
    string app = $"rtmp://127.0.0.1:{port}/live";
    var color = new RtmpColorInfo { ColorConfig = new(8, 1, 1, 1) };
    await using var connection = new RtmpConnection();
    if (shared) await connection.ConnectAsync(new(app), token);
    await using var stream = shared ? new RtmpStream(connection) { ColorInfo = color } : null;
    using var session = shared ? null : new RtmpStreamSession(app + "/test") { ColorInfo = color };
    if (stream != null)
    {
        if (!connection.ServerCapabilities.SupportsMultitrack) throw new InvalidDataException("Missing capsEx.");
        await stream.PublishAsync("test", format, token);
        await stream.SendColorInfoAsync(color, token);
    }
    else
    {
        await session!.PublishAsync(format, token);
        await Reject<ArgumentException>(() => session.SendVideoAsync(new(default, default) { TrackId = 99 }, token));
        await Reject<ArgumentException>(() => session.SendAudioAsync(new(default, default) { TrackId = 99 }, token));
    }
    var packets = main.Packets.Concat(original.Packets);
    if (format.IsMultitrack)
        packets = packets.Concat(camera.Packets).Concat(rendition.Packets).Concat(translation.Packets);
    int expectedWidth = videoId switch { 0 => 160, 7 => 128, _ => 96 };
    int width = 0;
    foreach (var (picture, sample) in packets.OrderBy(p => p.Sample.PresentationTime))
    {
        if (picture)
        {
            if (stream != null) await stream.SendVideoAsync(sample, token);
            else await session!.SendVideoAsync(sample, token);
            if (sample.TrackId != videoId) continue;
            await Task.Delay(25, token);
            if (input.GetVideo() is { } frame)
            {
                width = frame.Width;
                if (width != expectedWidth) throw new InvalidDataException($"Unexpected width {width}.");
            }
        }
        else if (stream != null) await stream.SendAudioAsync(sample, token);
        else await session!.SendAudioAsync(sample, token);
    }
    double hz = observer.Frequency();
    if (width != expectedWidth || observer.Images < 5 || Math.Abs(hz - (audioId == 0 ? 440 : 880)) > 20 ||
        badStamp != 0 || videoStamps == 0 || audioStamps == 0 || input.ReceivedColorInfo != (videoId == 0 ? color : null))
        throw new InvalidDataException($"Playback {input.State}, width={width}, frames={observer.Images}, Hz={hz}, stamps={videoStamps}/{audioStamps}/{badStamp}.");
    if (stream != null) await stream.CloseAsync(token);
    else await session!.CloseAsync(token);
    Console.WriteLine($"PASS shared={shared}, multi={format.IsMultitrack}, IDs={videoId}/{audioId}, {width}px, {hz:F1} Hz.");
}

// Inspect the exact receive buffer, including when a selected payload fails synchronously.
static void CheckTagRestoration()
{
    var sink = typeof(VideoCodec).Assembly.GetType("HaishinKit.Playback.DecodedMediaPlayback", true)!;
    var playback = Activator.CreateInstance(sink, [48_000, 2, TimeProvider.System])!;
    var type = typeof(RtmpInput).Assembly.GetType("HaishinKit.Streaming.Rtmp.RtmpMediaDecoder", true)!;
    using var receiver = (IDisposable)Activator.CreateInstance(type, [playback, null, null, false, false])!;
    var decode = type.GetMethod("Decode", BindingFlags.Instance | BindingFlags.NonPublic)!
        .CreateDelegate<Action<byte, uint, Span<byte>>>(receiver);

    void RejectTag<T>(byte[] tag) where T : Exception
    {
        var wire = tag.ToArray();
        try { decode(8, 0, tag); throw new IOException("Accepted an invalid RTMP audio tag."); }
        catch (T) { }
        if (!tag.AsSpan().SequenceEqual(wire))
            throw new IOException("A failed decode changed the RTMP message.");
    }

    RejectTag<NotSupportedException>([0x97, 2, 0, 0, 1, 2, .. "xxxx"u8]);
    RejectTag<NotSupportedException>([0x97, 2, 0, 0, 1, 5, 0x22, .. "Opus"u8, 7, 0, 0, 0, .. "xxxx"u8, 0, 0, 0, 0]);
    // A skipped track still needs a complete payload.
    RejectTag<InvalidDataException>([0x95, 0x12, .. "Opus"u8, 7, 0, 0, 1]);

    // Ignore the unknown codec on track 7. SequenceEnd on track 0 needs no decoder.
    byte[] grouped = [0x97, 2, 0, 0, 1, 5, 0x22, .. "xxxx"u8, 7, 0, 0, 0, .. "Opus"u8, 0, 0, 0, 0];
    var original = grouped.ToArray();
    decode(8, 0, grouped);
    long before = GC.GetAllocatedBytesForCurrentThread();
    for (uint i = 1; i <= 1024; ++i) decode(8, i, grouped);
    if (GC.GetAllocatedBytesForCurrentThread() != before || !grouped.AsSpan().SequenceEqual(original))
        throw new IOException("Grouped tag decoding allocated memory or changed the RTMP message.");
    Console.WriteLine("PASS ModEx and grouped header restoration on success and failure, allocation-free tag dispatch.");
}

static async Task Reject<T>(Func<Task> action) where T : Exception
{
    try { await action(); }
    catch (T) { return; }
    throw new InvalidOperationException($"Expected {typeof(T).Name}.");
}

static (VideoStreamFormat Format, List<Packet> Packets) Pictures(byte id, int width, int height)
{
    const VideoStreamCodec codec = VideoStreamCodec.H264AnnexB;
    using var encoder = VideoCodecRegistry.Shared.CreateEncoder(codec, new(width, height, 25, 300_000));
    var format = new VideoStreamFormat(codec, width, height, 25, encoder.ReadSequenceHeader());
    var packets = new List<Packet>();
    void Collect(IReadOnlyList<EncodedSample> batch)
    {
        foreach (var picture in batch)
            packets.Add(new(true, new(picture.Data, TimeSpan.FromTicks(picture.Timestamp))
                { TrackId = id, NanosecondRemainder = (byte)(1 + id) }));
    }
    byte[] nv12 = new byte[width * height * 3 / 2];
    Array.Fill(nv12, (byte)128);
    for (int frame = 0; frame < FixtureFrames; frame++)
    {
        nv12.AsSpan(0, width * height / 2).Fill((byte)(32 + frame * 3));
        Collect(encoder.Encode(nv12, frame * 400_000L, 400_000));
    }
    Collect(encoder.Drain());
    return (format, packets);
}

static (AudioStreamFormat Format, List<Packet> Packets) Tone(byte id, int hz, AudioStreamCodec codec)
{
    using var encoder = AudioCodecRegistry.Shared.CreateEncoder(codec, new());
    short[] pcm = new short[encoder.SamplesPerFrame * 2];
    var packets = new List<Packet>();
    for (int start = 0; start < FixtureFrames * SamplesPerVideoFrame; start += encoder.SamplesPerFrame)
    {
        for (int i = 0; i < encoder.SamplesPerFrame; i++)
            pcm[i * 2] = pcm[i * 2 + 1] = (short)(8000 * Math.Sin(2 * Math.PI * hz * (start + i) / 48_000));
        var packet = encoder.Encode(pcm);
        if (packet.Length > 0)
            packets.Add(new(false, new(packet, TimeSpan.FromMilliseconds(start / 48))
                { TrackId = id, NanosecondRemainder = (byte)(1 + id) }));
    }
    return (encoder.GetStreamFormat(), packets);
}

readonly record struct Packet(bool Video, StreamSample Sample);

sealed class Observer : IStreamPlaybackObserver
{
    public int Images;
    private readonly List<short> pcm = [];
    public void OnVideoFrame(TimeSpan presentationTime) => Interlocked.Increment(ref Images);
    public void OnAudioBuffer(TimeSpan presentationTime, ReadOnlySpan<short> samples, int sampleRate, int channels)
    {
        lock (pcm)
            for (int i = 0; i < samples.Length; i += channels) pcm.Add(samples[i]);
    }

    public double Frequency()
    {
        lock (pcm)
        {
            if (pcm.Count < 24_000) return 0;
            int crossings = 0;
            for (int i = 4800; i < pcm.Count; i++)
                if (pcm[i - 1] <= 0 && pcm[i] > 0) crossings++;
            return crossings * 48_000d / (pcm.Count - 4800);
        }
    }
}
