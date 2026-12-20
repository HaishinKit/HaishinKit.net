using HaishinKit.Playback;
using HaishinKit.Mixer.Video;
using HaishinKit.Mixer.Screens;
using HaishinKit.Streaming;

static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
var cursor = new StreamPlaybackCursor();
var source = new Fake { Video = new ScreenFrame(new byte[6], 2, 2) };
cursor.Select(source, PlaybackCatchUpPolicy.MissingStartupAudio);
Check(cursor.ReadAudio() is null && source.Reads.SequenceEqual(new long[] { 0, 960 }), "startup must catch up only one block");
cursor.ReadAudio();
Check(source.Reads.SequenceEqual(new long[] { 0, 960, 1920, 2880 }), "startup catch-up remains bounded per call");
source.Audio = new ScreenAudioFrame(new short[1920], 2);
cursor.ReadAudio();
Check(source.Reads.Count == 5, "present silence must not be skipped");
source.Audio = null;
cursor.ReadAudio();
Check(source.Reads.Count == 6, "missing audio after silence must not restart catch-up");
cursor.Select(source, PlaybackCatchUpPolicy.MissingStartupAudio);
Check(cursor.NextAudioSample == 5760, "selecting same source must preserve timeline");
var replacement = new Fake();
cursor.Select(replacement, PlaybackCatchUpPolicy.MissingStartupAudio);
cursor.ReadAudio();
Check(replacement.Reads.SequenceEqual(new long[] { 0 }), "replacement resets offset; no startup catch-up before video");
cursor.Select(null);
cursor.ReadAudio(); cursor.Drain();
Check(cursor.NextAudioSample == 0 && replacement.DisposeCount == 0, "null source must reset without owning old source");

var startup = new Fake { Video = new ScreenFrame(new byte[6], 2, 2) };
startup.Responses.Enqueue(null);
startup.Responses.Enqueue(new ScreenAudioFrame(new short[] { 123, -123 }, 2));
cursor.Select(startup, PlaybackCatchUpPolicy.MissingStartupAudio);
Check(cursor.ReadAudio()?.Samples.Span[0] == 123 && startup.Reads.Count == 2, "return the extra startup block without discarding its signal");
cursor.ReadAudio();
Check(startup.Reads.Count == 3, "successful extra startup read ends catch-up");

source = new Fake { Video = new ScreenFrame(new byte[6], 2, 2), Audio = new ScreenAudioFrame(new short[1920], 2) };
cursor.Select(source, PlaybackCatchUpPolicy.RepeatedPausedVideo);
for (int i=0;i<10;i++) cursor.Drain();
Check(source.Reads.Count == 10, "paused catch-up must wait for ten repeats after initial frame");
cursor.Drain();
Check(source.Reads.Count == 12 && source.Reads.Select((v,i)=>v==i*960L).All(v=>v), "eleventh drain must add only one sequential block");
for (int i=0;i<10;i++) cursor.Drain();
Check(source.Reads.Count == 23, "continued paused catch-up limited to one extra block per ten ticks");
cursor.Resume();
for (int i=0;i<10;i++) cursor.Drain();
Check(source.Reads.Count == 33, "resume resets repeated-frame history");
source.Video = new ScreenFrame(new byte[6], 2, 2);
cursor.Drain();
Check(source.Reads.Count == 34, "new video identity resets repeated-frame history");
source.Audio = null;
for(int i=0;i<20;i++) cursor.Drain();
Check(source.Reads.Count == 54, "missing PCM cannot trigger paused extra reads");
cursor.Reset(); cursor.ReadAudio();
Check(source.Reads[^1] == 0, "explicit reset restarts sample timeline");

source = new Fake { Video = new ScreenFrame(new byte[6],2,2) };
cursor.Select(source, PlaybackCatchUpPolicy.None);
for(int i=0;i<30;i++) cursor.Drain();
Check(source.Reads.Count == 30, "disabled policies must advance exactly one block");
Check(source.DisposeCount == 0, "cursor must not dispose source");
Console.WriteLine("PASS: receiver cursor replacement/reset, missing versus silent startup, bounded reads, paused repeats/resume and ownership");

// Selecting the same policy explicitly must preserve the head selected by default.
// No network connection or native decoder is needed to check the cursor contract.
async Task CheckDefault(IStreamPlayback input, PlaybackCatchUpPolicy policy)
{
    await using var lifetime = input;
    cursor.Select(input);
    cursor.ReadAudio();
    cursor.Select(input, policy);
    Check(cursor.NextAudioSample == 960, $"Unexpected default policy for {input.GetType().FullName}");
    cursor.Select(input, PlaybackCatchUpPolicy.None);
    Check(cursor.NextAudioSample == 0, "explicit policy override did not reset the timeline");
}
await CheckDefault(new HaishinKit.Streaming.Rtmp.RtmpInput(), PlaybackCatchUpPolicy.RepeatedPausedVideo);
await CheckDefault(StreamSessionFactory.CreateRtmpListenerSession(0), PlaybackCatchUpPolicy.RepeatedPausedVideo);
await CheckDefault(new HaishinKit.Streaming.Srt.SrtListener(), PlaybackCatchUpPolicy.MissingStartupAudio);
await CheckDefault(StreamSessionFactory.CreateSrtListenerSession(System.Net.IPAddress.Loopback, 0), PlaybackCatchUpPolicy.MissingStartupAudio);
Console.WriteLine("PASS: RTMP and SRT cursor defaults for transports and sessions");

var playback = new Fake();
using var video = new MediaOutputScreenObject(playback);
var placement = new ScreenPlacement(4, 6, 128, 128, Fit: true);
var screen = new Screen([video.CreateScreenObject(Guid.NewGuid(), "Remote", placement)]);
Check(screen.VideoAt(0).IsEmpty, "An empty source must be invisible");
byte[] pixels = new byte[12];
byte[] alpha = [1,2,3,4,5,6,7,8];
playback.Video = new ScreenFrame(pixels, 4, 2, alpha) { Format = VideoLayerFormat.Nv12Bt709 };
Check(screen.VideoAt(1) is [{ X: 4, Y: 38, DrawWidth: 128, DrawHeight: 64, Format: VideoLayerFormat.Nv12Bt709 }] &&
    screen.VideoAt(2)[0].Alpha.Span.SequenceEqual(alpha), "Playback aspect, alpha or color format lost");
Check(screen.AudioAt(0, 960).IsEmpty && playback.Reads.Count == 0, "Video consumed playback audio");
using var sink = new MediaOutputScreenObject();
IStreamPlaybackOutput output = sink;
output.OnVideo(playback.Video);
pixels[0] = 66; alpha[0] = 77;
Check(sink.GetFrame(0) is { } copy && copy.Pixels.Span[0] == 0 && copy.Alpha.Span[0] == 1 &&
    copy.Format == VideoLayerFormat.Nv12Bt709, "Borrowed callback data was retained");
sink.Clear();
Check(sink.GetFrame(1) == null, "Previous callback frame survived reset");
sink.Dispose();
output.OnVideo(playback.Video);
Check(sink.GetFrame(2) == null, "Late output resurrected disposed frame");
playback.Video = null;
Check(screen.VideoAt(3).IsEmpty, "Stopped playback left a stale frame");
playback.Video = new ScreenFrame(new byte[12], 2, 2) { Format = VideoLayerFormat.P010HlgBt2020 };
Check(screen.VideoAt(4)[0].Format == VideoLayerFormat.P010HlgBt2020, "Replacement format lost");
video.Dispose();
Check(screen.VideoAt(5).IsEmpty && playback.DisposeCount == 0, "Placement took ownership of playback");
Console.WriteLine("PASS: protocol-independent video placement, audio isolation, callback ownership and detach");

#if WINDOWS
// Use a custom scheme to ensure the screen object never depends on the transport type.
var registry = new StreamSessionRegistry();
var custom = new Fake { Video = new ScreenFrame(new byte[6], 2, 2) };
var lifetime = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
registry.RegisterPlayback("fixture", (_, _) => Task.FromResult<(IStreamPlayback, Task)>((custom, lifetime.Task)));
await using var session = registry.CreatePlaybackSession("fixture://test/stream");
using var direct = new MediaOutputScreenObject(session);
using var target = new MediaOutputScreenObject();
session.RegisterPlaybackOutput(target);
await session.ConnectAsync();
Check(direct.GetFrame(0) != null && custom.Reads.Count == 0, "Session pull consumed audio");
Check(session.DeliverPlayback(0, 960) && target.GetFrame(0) != null, "Session did not deliver registered video");
session.UnregisterPlaybackOutput(target);
target.Clear();
session.DeliverPlayback(960, 960);
Check(target.GetFrame(1) == null, "Unregistered output received a frame");
lifetime.TrySetResult();
await session.CloseAsync();
Check(direct.GetFrame(1) == null && custom.DisposeCount == 1, "Session close did not detach the transport");
Console.WriteLine("PASS: custom StreamSession playback through direct and registered screen outputs");
#endif

sealed class Fake : IStreamPlayback
{
    public readonly List<long> Reads = [];
    public ScreenFrame? Video;
    public ScreenAudioFrame? Audio;
    public readonly Queue<ScreenAudioFrame?> Responses = [];
    public int DisposeCount;
    public ScreenFrame? GetVideo() => Video;
    public ScreenAudioFrame? GetAudio(long firstSample, int samplesPerChannel)
    {
        if (samplesPerChannel != 960) throw new Exception("unexpected read size");
        Reads.Add(firstSample); return Responses.Count > 0 ? Responses.Dequeue() : Audio;
    }
    public ValueTask DisposeAsync() { DisposeCount++; return ValueTask.CompletedTask; }
}
