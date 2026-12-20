using System.Reflection;
using HaishinKit.Playback;
using HaishinKit.Mixer.Screens;

var type = typeof(MediaPlaybackClock).Assembly.GetType("HaishinKit.Playback.DecodedMediaPlayback")!;
void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
// Simulate an exclusive decoder, two independent synchronous readers and a retained public snapshot.
{
    var time = new ManualTime();
    var playback = Activator.CreateInstance(type, [48000, 2, time])!;
    object? Internal(string name, params object?[] values) =>
        type.GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(playback, values);
    byte[] Rent(int length = 6) => (byte[])Internal("RentPicture", length)!;
    void Queue(byte[] bytes, int i) => Internal("AddOwnedVideo", new ScreenFrame(bytes, 2, 2),
        TimeSpan.FromMilliseconds(i * 20), TimeSpan.FromMilliseconds(20));
    ScreenFrame Read(PlaybackVideoReader reader) => (ScreenFrame)Internal("ReadVideo", reader)!;
    var a = new PlaybackVideoReader();
    var b = new PlaybackVideoReader();
    byte[][] original = new byte[24][];
    for (int i = 0; i < 24; i++)
    {
        type.GetMethod("AddAudio")!.Invoke(playback, [TimeSpan.FromMilliseconds(i * 20), new short[1920]]);
        original[i] = Rent();
        original[i][0] = (byte)i;
        Queue(original[i], i);
    }
    var identity = Internal("ReadVideoIdentity");
    Check(identity != null && ReferenceEquals(identity, Internal("ReadVideoIdentity")), "Draining changed frame identity.");
    var copy = Read(a);
    var independent = Read(b);
    Check(ReferenceEquals(copy, Read(a)) && copy.Pixels.Span[0] == 0, "Repeated read changed the picture.");
    time.Advance(TimeSpan.FromMilliseconds(20));
    var second = Read(a);
    Check(copy.Pixels.Equals(second.Pixels) && second.Pixels.Span[0] == 1 && independent.Pixels.Span[0] == 0,
        "Readers failed to reuse or isolate their own storage.");
    var recycled = Rent();
    Check(ReferenceEquals(recycled, original[0]), "Consumed frame not recycled.");
    var retained = (ScreenFrame)type.GetMethod("ReadVideo")!.Invoke(playback, null)!;
    Check(ReferenceEquals(second, Read(a)), "Public GetVideo changed the synchronous reader's picture identity.");
    time.Advance(TimeSpan.FromMilliseconds(20));
    _ = Read(a);
    Check(!ReferenceEquals(Rent(), original[1]), "Public frame recycled.");
    Queue(recycled, 23);
    Check(ReferenceEquals(Rent(), recycled), "Rejected timestamp leaked its frame.");
    for (int i = 24; i < 28; i++) Queue(Rent(), i);
    Check(ReferenceEquals(Rent(), original[3]), "Queue eviction did not recycle the oldest pending frame.");
    Check(Rent(12).Length == 12, "Wrong buffer size after resolution change.");
    type.GetMethod("Clear")!.Invoke(playback, null);
    Check(Internal("ReadVideo", a) == null && retained.Pixels.Span[0] == 1, "Reset invalidated retained video.");
    // Simulate a larger coded surface followed by display cropping to a separate packed array.
    _ = Rent(12);
    var cropped = new byte[6];
    type.GetMethod("AddAudio")!.Invoke(playback, [TimeSpan.Zero, new short[48000]]);
    for (int i = 0; i < 16; i++) Queue(i == 0 ? cropped : new byte[6], i);
    Check(Read(a).Pixels.Equals((ReadOnlyMemory<byte>)cropped), "Cropped frame was copied into incompatible storage.");
    Console.WriteLine("PASS: exclusive video reuse, independent readers, retained frames, rejection, eviction, crop and resize");
}
// A listener outlives individual publishers. A gap must release the reader's previous picture.
await using (var listener = new HaishinKit.Streaming.Srt.SrtListener())
{
    var playback = listener.GetType().GetField("playback", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(listener)!;
    var reader = new PlaybackVideoReader();
    ScreenFrame Publish(byte value)
    {
        var bytes = (byte[])type.GetMethod("RentPicture", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(playback, [6])!;
        bytes[0] = value;
        type.GetMethod("AddAudio")!.Invoke(playback, [TimeSpan.Zero, new short[48000]]);
        type.GetMethod("AddOwnedVideo", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(playback,
            [new ScreenFrame(bytes, 2, 2), TimeSpan.Zero, TimeSpan.FromMilliseconds(500)]);
        return reader.Read(listener) ?? throw new Exception("Missing publisher video.");
    }
    var first = Publish(1);
    type.GetMethod("Clear")!.Invoke(playback, null);
    Check(reader.Read(listener) == null, "Listener exposed the disconnected publisher.");
    var next = Publish(2);
    Check(!first.Pixels.Equals(next.Pixels) && next.Pixels.Span[0] == 2, "Reader kept storage across publishers.");
    Console.WriteLine("PASS: idle listener releases reader storage between publishers");
}
// The public Streaming SRT input follows a caller that skips a PCM block.
await using (var listener = new HaishinKit.Streaming.Srt.SrtListener())
{
    var playback = typeof(HaishinKit.Streaming.Srt.SrtListener)
        .GetField("playback", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(listener)!;
    for (int i = 0; i < 24; i++)
    {
        var pts = TimeSpan.FromMilliseconds(i * 20);
        type.GetMethod("AddAudio")!.Invoke(playback, [pts, Enumerable.Repeat((short)(i + 1), 1920).ToArray()]);
        type.GetMethod("AddVideo")!.Invoke(playback, [pts, TimeSpan.FromMilliseconds(20), new ScreenFrame(new byte[6], 2, 2), null]);
    }
    Check(listener.GetAudio(0, 960) is ScreenAudioFrame first &&
        listener.GetAudio(1920, 960) is ScreenAudioFrame next && next.Samples.Span[0] == first.Samples.Span[0] + 2,
        "SRT replayed consumed audio after a forward jump.");
}

void Run(int fps, bool reset = false, bool managed = false, bool delayedVideo = true, bool silence = false, TimeSpan? reportedDuration = null)
{
    var time = new ManualTime();
    var playback = Activator.CreateInstance(type, [48000, 2, time])!;
    object? Call(string method, params object?[] values) => type.GetMethod(method)!.Invoke(playback, values);
    void Audio(double seconds, short sample = 1200) => Call("AddAudio", TimeSpan.FromSeconds(seconds), Enumerable.Repeat(silence ? (short)0 : sample, 1920).ToArray());
    void Video(double seconds, int marker) => Call("AddVideo", TimeSpan.FromSeconds(seconds), reportedDuration ?? TimeSpan.FromSeconds(1d / fps), new ScreenFrame(new byte[]{(byte)marker,40,40,40,128,128},2,2), null);
    if (reset)
    {
        for (int i = 0; i < 40; i++) Audio(i * .02);
        for (int i = 0; i < 24; i++) Video(i / (double)fps, i);
        Check(Call("ReadVideo") is not null,"reset fixture never showed old video");
        Call("Clear");
        Check(Call("ReadVideo") is null,"reset retained old picture");
    }
    // A decoder supplies its first video late, after PCM has already accumulated.
    // Both tracks now advance in real time, preserving the initial timestamp gap.
    double videoStart = delayedVideo ? 2 : 0;
    double rate = fps;
    for (int i=0;i<128;i++) Audio(i*.02);
    for (int i=0;i<24;i++) Video(videoStart+i/rate,i);
    if (!delayedVideo) Check(Call("ReadVideo") is not null, "aligned startup has no video");
    int seen=0, producedVideo=24; ScreenFrame? prior=null; long offset=0;
    for (int tick=0;tick<150;tick++)
    {
        time.Advance(TimeSpan.FromMilliseconds(20));
        Audio(2.56+tick*.02);
        while (producedVideo/rate < 24/rate+(tick+1)*.02)
        { Video(videoStart+producedVideo/rate,producedVideo); producedVideo++; }
        var audio=(ScreenAudioFrame?)Call("ReadAudio",offset,960,managed);offset+=960;
        var video=(ScreenFrame?)Call("ReadVideo");
        if (video!=null && !ReferenceEquals(prior,video)) { seen++;prior=video; }
        if (tick==1) Check(video!=null && audio is not null,$"black startup: fps={fps}, reset={reset}, managed={managed}, delayed={delayedVideo}");
    }
    Check(seen>10,"video stopped advancing");
}
foreach (int fps in new[] { 30, 60, 120 })
foreach (bool managed in new[] { false, true })
{
    Run(fps, managed: managed);
    Run(fps, reset: true, managed: managed);
    Run(fps, managed: managed, delayedVideo: false);
}
Run(30, silence: true);
foreach (int blockSamples in OperatingSystem.IsWindows() ? new[] { 960, 480, 240, 120 } : Array.Empty<int>())
{
    // At 15 fps the Windows SRT path can deliver 3.4 s of audio before
    // the first 0.6 s of video. Evicting the first PCM blocks stalls both.
    var time = new ManualTime();
    var playback = Activator.CreateInstance(type, [48000, 2, time])!;
    object? Call(string name, params object?[] values) => type.GetMethod(name)!.Invoke(playback, values);
    for (int sample = 0; sample < 48_000 * 34 / 10; sample += blockSamples)
        Call("AddAudio", TimeSpan.FromSeconds(sample / 48000d), Enumerable.Repeat((short)42, blockSamples * 2).ToArray());
    for (int i = 0; i < 10; i++)
        Call("AddVideo", TimeSpan.FromSeconds(i / 15d), TimeSpan.FromSeconds(1d / 15), new ScreenFrame(new byte[6], 2, 2), null);
    Check(Call("ReadVideo") is not null && Call("ReadAudio", 0L, 960, false) is ScreenAudioFrame sound &&
        sound.Samples.Span[0] == 42, "15 fps Windows startup lost audio/video overlap");
    Console.WriteLine($"PASS: Windows 15 fps SRT startup with delayed video, {blockSamples} samples per channel");
}
// Media Foundation H.264 and VPx can report a nominal 30 fps duration even with 120 fps timestamps.
Run(120, delayedVideo: false, reportedDuration: TimeSpan.FromTicks(333333));
Run(120, managed: true, reset: true, reportedDuration: TimeSpan.FromTicks(333333));
// Disjoint initial tracks must keep buffering; audio-only silence is real media.
{
    var time = new ManualTime();
    var playback = Activator.CreateInstance(type,[48000,2,time])!;
    object? Call(string name, params object?[] values)=>type.GetMethod(name)!.Invoke(playback,values);
    for(int i=0;i<20;i++)
    {
        Call("AddAudio",TimeSpan.FromMilliseconds(i*20),new short[1920]);
        Call("AddVideo",TimeSpan.FromSeconds(2+i/30d),TimeSpan.FromSeconds(1d/30),new ScreenFrame(new byte[6],2,2),null);
    }
    Check(Call("ReadVideo") is null && Call("ReadAudio",0L,960,false) is null,"disjoint tracks started before overlap");
    for(int i=0;i<30;i++) Call("AddAudio",TimeSpan.FromSeconds(2+i*.02),new short[1920]);
    Check(Call("ReadVideo") is not null,"overlap failed to start");
    Check(Call("ReadAudio",0L,960,false) is ScreenAudioFrame a && a.Samples.Span.IndexOfAnyExcept((short)0)<0,"silent overlap discarded");
    time.Advance(TimeSpan.FromMilliseconds(20));
    Check(Call("ReadAudio",960L,960,false) is not null,"steady PCM lost after handoff");
}
// Preview, mixer, idle fallback, then a new mixer head must use one source timeline.
{
    var time = new ManualTime();
    var playback = Activator.CreateInstance(type, [48000, 2, time])!;
    object? Call(string name, params object?[] values) => type.GetMethod(name)!.Invoke(playback, values);
    var frames = new List<ScreenFrame>();
    for (int i = 0; i < 20; i++)
    {
        var pts = TimeSpan.FromMilliseconds(i * 20);
        frames.Add(new ScreenFrame(new byte[6], 2, 2));
        Call("AddAudio", pts, Enumerable.Repeat((short)(i + 1), 1920).ToArray());
        Call("AddVideo", pts, TimeSpan.FromMilliseconds(20), frames[i], null);
    }
    time.Advance(TimeSpan.FromMilliseconds(60));
    Check(ReferenceEquals(Call("ReadVideo"), frames[3]), "preview clock did not advance");
    Check(Call("ReadAudio", 0L, 960, false) is ScreenAudioFrame a && a.Samples.Span[0] == 4,
        "first mixer read lost preview time");
    time.Advance(TimeSpan.FromMilliseconds(160));
    var held = Call("ReadVideo");
    time.Advance(TimeSpan.FromMilliseconds(40));
    var resumed = Call("ReadVideo");
    Check(!ReferenceEquals(held, resumed) && resumed is ScreenFrame, "preview stalled after audio stopped");
    int index = frames.IndexOf((ScreenFrame)resumed!);
    Check(index >= 5 && Call("ReadAudio", 0L, 960, true) is ScreenAudioFrame b && b.Samples.Span[0] == index + 1,
        "managed audio head did not resume on the displayed frame");
}
// A full 125 fps queue holds only 192 ms. At exactly 40 ms of overlap,
// the first read may occur one 20 ms mixer tick after the queue becomes ready.
foreach (int delay in new[] { 0, 15, 20 })
foreach (bool managed in new[] { false, true })
{
    var time = new ManualTime();
    var playback = Activator.CreateInstance(type, [48000, 2, time])!;
    object? Call(string name, params object?[] values) => type.GetMethod(name)!.Invoke(playback, values);
    for (int i = 0; i < 15; i++)
        Call("AddAudio", TimeSpan.FromMilliseconds(i * 20), Enumerable.Repeat((short)42, 1920).ToArray());
    for (int i = 0; i < 24; i++)
        Call("AddVideo", TimeSpan.FromMilliseconds(280 + i * 8), TimeSpan.FromMilliseconds(8), new ScreenFrame(new byte[6], 2, 2), null);
    Check(Call("ReadVideo") == null, "short queue started with only 20 ms of overlap");
    Call("AddAudio", TimeSpan.FromMilliseconds(300), Enumerable.Repeat((short)42, 1920).ToArray());
    int nextVideo = 8;
    ScreenFrame? previous = null;
    for (int tick = 0; tick < 20; tick++)
    {
        time.Advance(TimeSpan.FromMilliseconds(tick == 0 ? delay : 20));
        while (nextVideo <= delay + tick * 20)
        {
            Call("AddVideo", TimeSpan.FromMilliseconds(464 + nextVideo), TimeSpan.FromMilliseconds(8), new ScreenFrame(new byte[6], 2, 2), null);
            nextVideo += 8;
        }
        var picture = (ScreenFrame?)Call("ReadVideo");
        Check(picture != null && !ReferenceEquals(previous, picture),
            $"short queue froze video at tick {tick}, initial delay {delay} ms, managed={managed}");
        previous = picture;
        Check(Call("ReadAudio", tick * 960L, 960, managed) is ScreenAudioFrame pcm && pcm.Samples.Span.IndexOfAnyExcept((short)42) < 0,
            $"short queue lost PCM at tick {tick}, initial delay {delay} ms, managed={managed}");
        // PCM consistently arrives just after each mixer read.
        Call("AddAudio", TimeSpan.FromMilliseconds(320 + tick * 20), Enumerable.Repeat((short)42, 1920).ToArray());
    }
    // Without another audio read, a full video queue cannot run ahead of the
    // last requested block while the audio clock is still active.
    time.Advance(TimeSpan.FromMilliseconds(60));
    for (int i = 0; i < 7; i++, nextVideo += 8)
        Call("AddVideo", TimeSpan.FromMilliseconds(464 + nextVideo), TimeSpan.FromMilliseconds(8), new ScreenFrame(new byte[6], 2, 2), null);
    Check(ReferenceEquals(Call("ReadVideo"), previous), "video ran beyond a stalled PCM block");
}
Console.WriteLine("PASS: late video, retained queue overlap, aligned/short/reset startup, legacy and managed clocks, advancing frames; no devices");
sealed class ManualTime : TimeProvider
{
    long ticks;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp()=>ticks;
    public void Advance(TimeSpan elapsed)=>ticks+=elapsed.Ticks;
}
