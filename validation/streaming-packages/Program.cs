using HaishinKit.Streaming;

var provider = args.Single();
string[] expected = provider switch
{
    "Base" => [],
    "All" => ["HaishinKit.Streaming", "HaishinKit.Streaming.Rtmp", "HaishinKit.Streaming.Srt", "HaishinKit.Streaming.WebRtc"],
    _ => ["HaishinKit.Streaming." + provider]
};
var deployed = Directory.EnumerateFiles(AppContext.BaseDirectory, "HaishinKit*.dll")
    .Select(Path.GetFileNameWithoutExtension).Where(n => n != "HaishinKit.csharp").Order(StringComparer.Ordinal);
if (!deployed.SequenceEqual(expected))
    throw new InvalidOperationException($"Unexpected deployment for {provider}: {string.Join(", ", deployed)}");

var registry = new StreamSessionRegistry();
#if TEST_All
registry.UseAll().UseAll();
#elif TEST_Rtmp
registry.UseRtmp().UseRtmp();
#elif TEST_Srt
registry.UseSrt().UseSrt();
#elif TEST_WebRtc
registry.UseWebRtc().UseWebRtc();
#endif

var format = new StreamPublishFormat(new(VideoStreamCodec.H264AnnexB, 160, 96, 30, default),
    new(AudioStreamCodec.Opus, 48000, 2, default));
foreach (var (name, url) in new[]
{
    ("Rtmp", "rtmp://127.0.0.1/live/test"), ("Rtmp", "rtmps://example.invalid/live/test"),
    ("Srt", "srt://127.0.0.1:9000"), ("Srt", "srt://:9000?mode=listener"),
    ("WebRtc", "https://example.invalid/session"), ("WebRtc", "http://127.0.0.1/session")
})
{
    Reject(() => StreamSessionFactory.CreatePublisher(url));
    if (provider != "All" && name != provider)
    {
        Reject(() => registry.CreatePublisher(url));
        continue;
    }
    using var transport = registry.CreatePublisher(url);
    if (transport.GetType().Assembly.GetName().Name != "HaishinKit.Streaming." + name)
        throw new InvalidOperationException("Unexpected transport assembly.");
    await using var tx = registry.CreatePublishingSession(url, format);
    await using var rx = registry.CreatePlaybackSession(url);
    if (tx.IsConnected || rx.IsConnected) throw new InvalidOperationException("Eager connection.");
}
#if TEST_All
StreamingProtocols.RegisterAll();
await using var rtmp = StreamSessionFactory.CreateRtmpListenerSession(0);
await using var srt = StreamSessionFactory.CreateSrtListenerSession(System.Net.IPAddress.Loopback, 0);
using var whip = StreamSessionFactory.CreatePublisher("https://example.invalid/whip");
#elif TEST_WebRtc
await DuplexValidation.RunAsync();
#endif
Console.WriteLine($"PASS {provider} deployment, registry isolation and protocol selection.");

static void Reject(Func<IStreamSession> create)
{
    try { using var unexpected = create(); }
    catch (ArgumentException error) when (error.ParamName == "destination") { return; }
    throw new InvalidOperationException("An unregistered provider was selected.");
}
