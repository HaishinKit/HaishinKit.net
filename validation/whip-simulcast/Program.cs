using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using HaishinKit.Streaming;
using HaishinKit.Streaming.WebRtc;
using static HaishinKit.Streaming.WebRtc.DataChannel;
using static System.Buffers.Binary.BinaryPrimitives;

static void Require(bool ok, string message)
{
    if (!ok) throw new InvalidDataException(message);
}

static byte[] Header(byte level) => [0, 0, 1, 0x67, 0x42, 0xe0, level, 1, 0, 0, 1, 0x68, level];
var video = new VideoStreamFormat(VideoStreamCodec.H264AnnexB, 1280, 720, 30, Header(31));
var audio = new AudioStreamFormat(AudioStreamCodec.Opus, 48000, 2, default);
var low = video with { Width = 640, Height = 360, DecoderConfiguration = Header(30) };
var format = new StreamPublishFormat(video, audio) { AdditionalVideoTracks = [new(7, low, SimulcastOf: 0)] };
using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
var ct = timeout.Token;
using var probe = new TcpListener(IPAddress.Loopback, 0);
probe.Start();
var url = new Uri($"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}/");
probe.Stop();
using var listener = new HttpListener();
listener.Prefixes.Add(url.ToString());
listener.Start();
using var sender = new WhipStreamSession(url, WhipMediaTracks.Video);
const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
typeof(WhipStreamSession).GetProperty("EnableKeyFrameRequests", hidden)!.SetValue(sender, true);
var consumePli = typeof(WhipStreamSession).GetMethod("ConsumeKeyFrameRequest", hidden)!.CreateDelegate<Func<bool>>(sender);

foreach (var invalid in new[]
{
    format with { AdditionalVideoTracks = [new(7, low)] },
    format with { AdditionalAudioTracks = [new(3, audio)] },
    format with { AdditionalVideoTracks = [new(7, low with { MaxBFrames = 1 }, SimulcastOf: 0)] },
    format with { AdditionalVideoTracks = [new(7, low with { Codec = VideoStreamCodec.Vp8 }, SimulcastOf: 0)] }
})
{
    try { await sender.PublishAsync(invalid, ct); throw new Exception("Accepted invalid format"); }
    catch (NotSupportedException) { }
}

HttpListenerResponse? response = null;
async Task<string> Offer(Task publish, bool av = false)
{
    var next = listener.GetContextAsync();
    if (await Task.WhenAny(publish, next) == publish) await publish;
    var post = await next.WaitAsync(ct);
    response = post.Response;
    using var reader = new StreamReader(post.Request.InputStream);
    string offer = await reader.ReadToEndAsync(ct);
    Require(offer.Split("m=video ").Length == 2 && offer.Contains("a=simulcast:send v0;v7") &&
        offer.Contains("a=rid:v0 send") && offer.Contains("a=rid:v7 send") && (av || offer.Contains("profile-level-id=42e01f")) &&
        offer.Contains("a=rtcp-fb:96 nack pli") && !offer.Split("m=audio ")[0].Contains("a=ssrc:"), "Malformed offer: " + offer);
    return offer;
}

void Answer(string sdp)
{
    response!.StatusCode = 201;
    response.RedirectLocation = "/session";
    response.ContentType = "application/sdp";
    response.Close(Encoding.UTF8.GetBytes(sdp), false);
}

async Task Delete()
{
    var context = await listener.GetContextAsync().WaitAsync(ct);
    Require(context.Request.HttpMethod == "DELETE", "Expected DELETE");
    context.Response.StatusCode = 204;
    context.Response.Close();
}

foreach (var invalid in new[] { "", "a=simulcast:recv v0", "a=simulcast:recv v0;~v7" })
{
    var failed = sender.PublishAsync(format, ct);
    string offer = await Offer(failed);
    var cleanup = Delete();
    Answer(offer.Replace("sendonly", "recvonly").Replace(" send\r\n", " recv\r\n")
        .Replace("a=simulcast:send v0;v7", invalid));
    try { await failed; throw new Exception("Accepted invalid answer"); }
    catch (IOException e) when (e.Message.Contains("simulcast")) { }
    await cleanup;
}

var packets = new ConcurrentQueue<byte[]>();
var gathered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
StateCallback onGather = (_, state, _) => { if (state == 2) gathered.TrySetResult(); };
ChannelMessageCallback onPacket = (_, ptr, length, _) =>
{
    byte[] bytes = new byte[length];
    Marshal.Copy(ptr, bytes, 0, length);
    packets.Enqueue(bytes);
};
MixerLoopback.Interceptor capture = (id, ptr, size, context) =>
{
    onPacket(id, ptr, size, context);
    return 0;
};
bool mixer = args.Contains("--mixer");
int peer = Check(rtcCreatePeerConnection(new Configuration { DisableAutoNegotiation = 1 }), "receiver");
int track = -1, sound = -1;
try
{
    // Route the video-only transport through the public session send and statistics APIs.
    Func<IStreamSession> factory = () => sender;
    await using var session = (StreamSession)Activator.CreateInstance(typeof(StreamSession), hidden, null,
        [factory, format], null)!;
    var publish = mixer ? Task.Run(() => MixerLoopback.Publish(url, ct), ct) : session.ConnectAsync(ct);
    string offer = await Offer(publish, mixer);
    var fmtp = offer.Split("\r\n").Single(line => line.StartsWith("a=fmtp:96 "));
    string description = "m=video 9 UDP/TLS/RTP/SAVPF 96\r\na=mid:video\r\na=recvonly\r\na=rtcp-mux\r\n" +
        $"a=rtpmap:96 H264/90000\r\n{fmtp}\r\na=rtcp-fb:96 nack pli\r\n";
    track = Check(rtcAddTrack(peer, description), "raw receiver track");
    if (mixer)
    {
        Require(offer.Contains("m=audio 0 UDP/TLS/RTP/SAVPF 111") && offer.Contains("a=bundle-only") &&
            offer.Contains("a=rtpmap:111 opus/48000/2"), "Missing bundled Opus track");
        sound = Check(rtcAddTrack(peer, "m=audio 9 UDP/TLS/RTP/SAVPF 111\r\na=mid:audio\r\na=recvonly\r\na=rtcp-mux\r\n" +
            "a=rtpmap:111 opus/48000/2\r\na=fmtp:111 stereo=1\r\n"), "Opus receiver");
        Check(MixerLoopback.rtcSetMediaInterceptorCallback(peer, capture), "capture bundled media");
    }
    else Check(rtcSetMessageCallback(track, onPacket), "packet callback");
    Check(rtcSetGatheringStateChangeCallback(peer, onGather), "gathering callback");
    Check(rtcSetRemoteDescription(peer, offer, "offer"), "apply offer");
    Check(rtcSetLocalDescription(peer, "answer"), "answer");
    await gathered.Task.WaitAsync(ct);
    var buffer = new byte[Check(rtcGetLocalDescription(peer, null, 0), "answer size")];
    Check(rtcGetLocalDescription(peer, buffer, buffer.Length), "read answer");
    string answer = Encoding.UTF8.GetString(buffer.AsSpan(0, buffer.Length - 1));
    // The raw receiver has no native simulcast API. Echo the sender's RTP extension maps.
    string maps = string.Join("\r\n", offer.Split("\r\n").Where(line => line.StartsWith("a=extmap:")));
    Answer(answer.Replace("a=mid:video\r\n", "a=mid:video\r\n" + maps +
        "\r\na=rid:v0 recv\r\na=rid:v7 recv\r\na=simulcast:recv v0;v7\r\n"));
    if (mixer)
    {
        var cleanup = Delete();
        if (await Task.WhenAny(publish, cleanup) == publish) await publish;
        await Task.WhenAll(cleanup, publish);
        MixerLoopback.Verify(packets.ToArray());
        return;
    }
    await publish;
    await session.SendAudioAsync(new StreamSample(new byte[] { 1 }, TimeSpan.Zero), ct);
    Require(session.GetTrackStatistics().Single(t => !t.IsVideo) is { Units: 0, Bytes: 0, Dropped: 1 },
        "Video-only WHIP counted an unaccepted audio packet.");

    byte[] frame = [0, 0, 1, 0x65, .. Enumerable.Repeat((byte)0x55, 2450)];
    foreach (byte id in new byte[] { 0, 7 })
    {
        if (id == 7) await Task.Delay(80, ct);
        Require(await session.SendVideoAsync(new StreamSample(frame, TimeSpan.FromSeconds(1)) { TrackId = id }, ct), "send failed");
    }
    while (packets.Count < 12) await Task.Delay(10, ct);
    var rtp = packets.Where(p => p[0] == 0x90).ToArray();
    var reports = packets.Where(p => p[1] == 200).ToArray();
    Require(rtp.Length == 10 && reports.Length == 2, "Expected two sets of SPS, PPS, FU-A and RTCP SR+SDES");
    var firstReport = reports.MinBy(p => ReadUInt64BigEndian(p.AsSpan(8)))!;
    var lastReport = reports.MaxBy(p => ReadUInt64BigEndian(p.AsSpan(8)))!;
    ulong ntpDelta = ReadUInt64BigEndian(lastReport.AsSpan(8)) - ReadUInt64BigEndian(firstReport.AsSpan(8));
    uint rtpDelta = unchecked(ReadUInt32BigEndian(lastReport.AsSpan(16)) - ReadUInt32BigEndian(firstReport.AsSpan(16)));
    Require(Math.Abs(ntpDelta * 90000.0 / (1L << 32) - rtpDelta) <= 2, "RID sender clocks diverged");
    var sources = new HashSet<uint>();
    foreach (byte id in new byte[] { 0, 7 })
    {
        string rid = $"v{id}";
        var layer = rtp.Where(p => Encoding.ASCII.GetString(p, 23, 2) == rid).ToArray();
        uint ssrc = ReadUInt32BigEndian(layer[0].AsSpan(8));
        Require(layer.Length == 5 && sources.Add(ssrc), "Invalid layer count or SSRC collision");
        ushort first = ReadUInt16BigEndian(layer[0].AsSpan(2));
        for (int i = 0; i < layer.Length; i++)
        {
            var p = layer[i];
            Require(p[1] == (i == 4 ? 224 : 96) && ReadUInt16BigEndian(p.AsSpan(2)) == (ushort)(first + i) &&
                ReadUInt32BigEndian(p.AsSpan(4)) == 90000 && ReadUInt32BigEndian(p.AsSpan(8)) == ssrc &&
                p.AsSpan(12, 11).SequenceEqual(new byte[] { 0xbe, 0xde, 0, 3, 0x14, 118, 105, 100, 101, 111, 0x21 }), "RTP header");
        }
        byte level = id == 0 ? (byte)31 : (byte)30;
        Require(layer[0][28] == 0x67 && layer[0][31] == level && layer[1][28] == 0x68 && layer[1][29] == level, "SPS/PPS");
        Require(layer[2][28] == 0x7c && layer[2][29] == 0x85 && layer[3][29] == 5 && layer[4][29] == 0x45 &&
            layer.Skip(2).SelectMany(p => p.Skip(30)).SequenceEqual(frame.Skip(4)), "FU-A fragmentation");
        var report = reports.Single(p => ReadUInt32BigEndian(p.AsSpan(4)) == ssrc);
        Require(ReadUInt32BigEndian(report.AsSpan(20)) == 5 && report[29] == 202 &&
            report.AsSpan().IndexOf(Encoding.ASCII.GetBytes("\x0c\x02" + rid)) >= 0, "SDES RID");
    }
    unsafe
    {
        byte* pli = stackalloc byte[12] { 0x81, 206, 0, 2, 0, 0, 0, 1, 0, 0, 0, 0 };
        WriteUInt32BigEndian(new Span<byte>(pli + 8, 4), sources.Last());
        Check(rtcSendMessage(track, pli, 12), "send PLI");
    }
    while (!consumePli()) await Task.Delay(10, ct);
    await Task.WhenAll(Delete(), session.CloseAsync(ct));
    Console.WriteLine("PASS WHIP simulcast negotiation, rejection, RTP, RTCP, PLI and cleanup");
}
finally
{
    if (sound >= 0) rtcDeleteTrack(sound);
    if (track >= 0) rtcDeleteTrack(track);
    rtcDeletePeerConnection(peer);
    GC.KeepAlive(onPacket);
    GC.KeepAlive(capture);
    GC.KeepAlive(onGather);
}
