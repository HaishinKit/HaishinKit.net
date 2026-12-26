using System.Reflection;
using HaishinKit.Playback;
using HaishinKit.Mixer.Screens;
using HaishinKit.Streaming;

var type = typeof(MediaPlaybackClock).Assembly.GetType("HaishinKit.Playback.DecodedMediaPlayback")!;
void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
await ManagedAudioCheck.Run();
// RTMP can start on video alone. Managed PCM polling must not drive the
// video clock until real samples arrive, even when the sample index jumps.
foreach (bool managed in new[] { false, true })
{
    var time = new ManualTime();
    var playback = Activator.CreateInstance(type, [48000, 2, time])!;
    object? Call(string method, params object?[] values) => type.GetMethod(method)!.Invoke(playback, values);
    void Queue(int start)
    {
        for (int i = 0; i < 15; i++)
            Call("AddVideo", TimeSpan.FromMilliseconds(start + i * 20), TimeSpan.FromMilliseconds(20),
                new ScreenFrame(new byte[] { (byte)i, 0, 0, 0, 128, 128 }, 2, 2), null);
    }
    int Picture() => Call("ReadVideo") is ScreenFrame frame ? frame.Pixels.Span[0] : -1;
    Queue(0);
    time.Advance(TimeSpan.FromSeconds(1));
    Check(Picture() == -1, "General playback no longer waits for PCM.");
    Call("Clear");
    type.GetProperty("AllowVideoOnly", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(playback, true);
    Queue(1000);
    time.Advance(TimeSpan.FromMilliseconds(299));
    Check(Picture() == -1, "Skipped audio grace period.");
    time.Advance(TimeSpan.FromMilliseconds(1));
    Check((bool)type.GetProperty("HasDecodedMedia")!.GetValue(playback)! &&
        !(bool)type.GetProperty("IsBuffering")!.GetValue(playback)!, "Readiness must advance before the first pull.");
    Check(Picture() == 0, "Video-only burst never started.");
    Check(Call("ReadAudio", 0L, 960, managed) == null, "Fabricated audio.");
    time.Advance(TimeSpan.FromMilliseconds(40));
    Check(Call("ReadAudio", 48000L, 960, managed) == null && Picture() == 2, "PCM polling moved video-only clock.");
    time.Advance(TimeSpan.FromMilliseconds(300));
    Check(Picture() == 14 && (bool)type.GetProperty("IsBuffering")!.GetValue(playback)!, "Video underflow missed.");
    Queue(2000);
    Check(Picture() == 0, "Video-only rebuffer failed.");
    time.Advance(TimeSpan.FromMilliseconds(40));
    for (int i = 0; i < 15; i++)
        Call("AddAudio", TimeSpan.FromMilliseconds(2000 + i * 20), Enumerable.Repeat((short)i, 1920).ToArray());
    Check(Call("ReadAudio", 96000L, 960, managed) is ScreenAudioFrame pcm && pcm.Samples.Span[0] == 2 && Picture() == 2,
        "Late audio did not join the video timeline.");
    Call("Clear");
    Queue(0);
    Check(Picture() == -1, "A new publisher inherited the previous grace period.");
    time.Advance(TimeSpan.FromMilliseconds(300));
    Check(Picture() == 0, "Previous publisher's audio prevented video-only playback.");
    Call("Clear");
    void Push(int i) => Call("AddVideo", TimeSpan.FromMilliseconds(i * 40), TimeSpan.FromMilliseconds(40),
        new ScreenFrame(new byte[] { (byte)i, 0, 0, 0, 128, 128 }, 2, 2), null);
    Push(0);
    time.Advance(TimeSpan.FromMilliseconds(300));
    for (int i = 1; i < 30; ++i) Push(i);
    var current = Picture();
    Check(current >= 6, "Burst evicted the video-only clock target.");
    for (int i = 30; i < 60; ++i)
    {
        time.Advance(TimeSpan.FromMilliseconds(40));
        Push(i);
        Check(Picture() == ++current, "Video-only clock stalled after a burst.");
    }
}
Console.WriteLine("PASS: RTMP video-only grace, clock, underflow, late PCM and reset");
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
    var stable = typeof(PlaybackVideoReader).GetMethod("HasStableIdentity", BindingFlags.NonPublic | BindingFlags.Instance)!
        .CreateDelegate<Func<ScreenFrame, bool>>(a);
    Check(stable(copy) && !stable(independent) && !stable(copy with { }),
        "Only this reader's own snapshot may identify a repeated CPU picture.");
    Check(ReferenceEquals(copy, Read(a)) && copy.Pixels.Span[0] == 0, "Repeated read changed the picture.");
    time.Advance(TimeSpan.FromMilliseconds(20));
    var second = Read(a);
    Check(stable(second) && !stable(copy), "A recycled pixel array kept a previous picture's identity.");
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
    var external = Read(a);
    Check(external.Pixels.Equals((ReadOnlyMemory<byte>)cropped) && !stable(external),
        "Cropped frame was copied or incorrectly marked as a reusable snapshot.");
    Console.WriteLine("PASS: exclusive video reuse, independent readers, retained frames, rejection, eviction, crop and resize");
}
// A listener outlives individual publishers. A gap must release the reader's previous picture.
await using (var listener = new HaishinKit.Streaming.Srt.SrtListener())
{
    var playback = listener.GetType().GetField("playback", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(listener)!;
    var reader = new PlaybackVideoReader();
    ScreenFrame Publish(byte value, bool retain = false)
    {
        var bytes = (byte[])type.GetMethod("RentPicture", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(playback, [6])!;
        bytes[0] = value;
        type.GetMethod("AddAudio")!.Invoke(playback, [TimeSpan.Zero, new short[48000]]);
        type.GetMethod("AddOwnedVideo", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(playback,
            [new ScreenFrame(bytes, 2, 2), TimeSpan.Zero, TimeSpan.FromMilliseconds(500)]);
        if (retain) _ = listener.GetVideo();
        return reader.Read(listener) ?? throw new Exception("Missing publisher video.");
    }
    var first = Publish(1);
    // A public read can withdraw a picture before the reader sees it.
    type.GetMethod("Clear")!.Invoke(playback, null);
    Check(Publish(3, retain: true).Pixels.Span[0] == 3, "Missing retained picture.");
    type.GetMethod("Clear")!.Invoke(playback, null);
    Check(reader.Read(listener) == null, "Listener exposed the disconnected publisher.");
    var next = Publish(2);
    Check(!first.Pixels.Equals(next.Pixels) && next.Pixels.Span[0] == 2, "Reader kept storage across publishers.");
    Console.WriteLine("PASS: idle listener releases reader storage between publishers");

    // Simulate a loop tick after removing the last output. No transport pull will
    // deliver a null frame to clear the reader, even if the publisher disconnects.
    await using var session = StreamSessionFactory.CreateRtmpListenerSession(0);
    using var output = new MediaOutputScreenObject();
    session.RegisterPlaybackOutput(output);
    session.UnregisterPlaybackOutput(output);
    var deliver = typeof(StreamSession).GetMethod("DeliverPlayback", BindingFlags.Instance | BindingFlags.NonPublic)!;
    var audioReader = ManagedAudioCheck.CreateReader(listener);
    var storage = audioReader.GetType().GetField("buffer", BindingFlags.Instance | BindingFlags.NonPublic)!;
    storage.SetValue(audioReader, new short[1920]);
    Check(deliver.Invoke(session, [0L, 960, null, reader, audioReader]) is false && storage.GetValue(audioReader) is null,
        "Idle loop delivered media or retained PCM.");
    var resumed = reader.Read(listener)!;
    Check(!next.Pixels.Equals(resumed.Pixels) && resumed.Pixels.Span[0] == 2,
        "Playback loop kept reader storage after removing its last output.");
    Console.WriteLine("PASS: idle playback loop releases reader storage after its last output is removed");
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
foreach (int blockSamples in new[] { 960, 480, 240, 120 })
foreach (bool managed in new[] { false, true })
{
    // A decoder can deliver 3.4 s of PCM before the first ten pictures at 15 fps.
    var time = new ManualTime();
    var playback = Activator.CreateInstance(type, [48000, 2, time])!;
    object? Call(string name, params object?[] values) => type.GetMethod(name)!.Invoke(playback, values);
    for (int sample = 0; sample < 48_000 * 34 / 10; sample += blockSamples)
        Call("AddAudio", TimeSpan.FromSeconds(sample / 48000d),
            Enumerable.Repeat((short)(1 + sample / 960), blockSamples * 2).ToArray());
    for (int i = 0; i < 10; i++)
        Call("AddVideo", TimeSpan.FromSeconds(i / 15d), TimeSpan.FromSeconds(1d / 15),
            new ScreenFrame(new byte[] { (byte)i, 0, 0, 0, 128, 128 }, 2, 2), null);
    Check(Call("ReadVideo") is ScreenFrame first && first.Pixels.Span[0] == 0,
        $"15 fps preview lost the first picture before PCM handoff, block={blockSamples}");
    for (int tick = 0; tick < 20; tick++)
    {
        Check(Call("ReadAudio", tick * 960L, 960, managed) is ScreenAudioFrame sound &&
            sound.Samples.Length == 1920 && sound.Samples.Span.IndexOfAnyExcept((short)(tick + 1)) < 0 &&
            Call("ReadVideo") is ScreenFrame picture && picture.Pixels.Span[0] == tick * 15 / 50,
            $"15 fps delayed video lost sync at tick {tick}, block={blockSamples}, managed={managed}");
        time.Advance(TimeSpan.FromMilliseconds(20));
    }
}
Console.WriteLine("PASS: 15 fps delayed video with 3.4 s of 2.5, 5, 10 and 20 ms PCM blocks on both clocks");
// Retaining both sides of a timestamp gap must not make the gap a valid starting point.
// At 15 fps wait for 300 ms of overlap. At 100 fps the full 24-frame queue needs 40 ms.
foreach (var (fps, pictures) in new[] { (15, 20), (100, 104) })
foreach (bool isolatedBlock in new[] { false, true })
{
    var playback = Activator.CreateInstance(type, [48000, 2, new ManualTime()])!;
    object? Call(string name, params object?[] values) => type.GetMethod(name)!.Invoke(playback, values);
    for (int ms = 0; ms < 5000; ms += 20)
        if (ms < 400 || ms >= 2000 || (isolatedBlock && ms == 1200))
            Call("AddAudio", TimeSpan.FromMilliseconds(ms), Enumerable.Repeat((short)(ms + 1), 1920).ToArray());
    void Picture(int i) => Call("AddVideo", TimeSpan.FromSeconds(1 + i / (double)fps), TimeSpan.FromSeconds(1d / fps),
        new ScreenFrame(new byte[] { (byte)i, 0, 0, 0, 128, 128 }, 2, 2), null);
    for (int i = 0; i < pictures - 1; i++) Picture(i);
    Check(Call("ReadVideo") is null && Call("ReadAudio", 0L, 960, false) is null,
        $"Started in a retained PCM gap at {fps} fps");
    Picture(pictures - 1);
    Check(Call("ReadVideo") is ScreenFrame first && first.Pixels.Span[0] == fps &&
        Call("ReadAudio", 0L, 960, false) is ScreenAudioFrame pcm && pcm.Samples.Span[0] == 2001,
        $"Failed to align with the first PCM after a gap at {fps} fps");
}
Console.WriteLine("PASS: startup across a retained PCM timestamp gap on regular and full video queues");
// The first mixer pull can arrive 20 ms after startup. Never spend its reserve on the lead.
foreach (var (fps, startMs) in new[] { (15, 380), (100, 380), (100, 340) })
{
    var time = new ManualTime();
    var playback = Activator.CreateInstance(type, [48000, 2, time])!;
    object? Call(string name, params object?[] values) => type.GetMethod(name)!.Invoke(playback, values);
    for (int ms = 0; ms < 5000; ms += 20)
        if (ms < 400 || ms >= 2000)
            Call("AddAudio", TimeSpan.FromMilliseconds(ms), Enumerable.Repeat((short)(ms + 1), 1920).ToArray());
    for (int i = 0; i < (fps == 15 ? 5 : 24); i++)
        Call("AddVideo", TimeSpan.FromMilliseconds(startMs) + TimeSpan.FromSeconds(i / (double)fps),
            TimeSpan.FromSeconds(1d / fps), new ScreenFrame(new byte[6], 2, 2), null);
    time.Advance(TimeSpan.FromMilliseconds(20));
    var first = (ScreenAudioFrame?)Call("ReadAudio", 0L, 960, false);
    if (startMs == 380)
        Check(first is null && Call("ReadVideo") is null, $"Started with just 20 ms before a gap at {fps} fps");
    else
        Check(first is { } pcm && pcm.Samples.Span.IndexOfAnyExcept((short)381) < 0,
            "Short-queue lead consumed the first mixer block before the gap");
}
// Count audio inside the video interval. A dropped packet after the first mixer
// block should delay startup by its duration, without requiring a lossless stream.
foreach (bool quantized in new[] { false, true })
{
    var playback = Activator.CreateInstance(type, [48000, 2, new ManualTime()])!;
    object? Call(string name, params object?[] values) => type.GetMethod(name)!.Invoke(playback, values);
    for (int i = 0; i < (quantized ? 120 : 20); i++)
        if (quantized || i % 8 != 4)
            Call("AddAudio", TimeSpan.FromMilliseconds(quantized ? (i * 5 + 1) / 2 : i * 20),
                new short[quantized ? 240 : 1920]);
    int count = quantized ? 15 : 17;
    for (int i = 0; i < count; i++)
    {
        Check(Call("ReadVideo") is null, "A missing packet counted towards the PCM reserve");
        Call("AddVideo", TimeSpan.FromMilliseconds(i * 20), TimeSpan.FromMilliseconds(20), new ScreenFrame(new byte[6], 2, 2), null);
    }
    Check(Call("ReadVideo") is not null, $"Audio rounding or packet loss prevented startup, quantized={quantized}");
}
Console.WriteLine("PASS: delayed first mixer pull, isolated PCM, packet loss and millisecond timestamps");
// Queue one second more than the retained PCM. At 1.300 s the pictures first
// overlap the expected audio head by 300 ms. A marker identifies each block.
foreach (var (blockSamples, retained) in new[]
{
    (48, 1536),    // Trimmed blocks hit the count limit before the time limit.
    (120, 1536),   // Both limits coincide at 2.5 ms.
    (480, 384), (960, 192),
    (1920, 128)    // Long packets keep the original 128 blocks even above 3.84 s.
})
{
    var playback = Activator.CreateInstance(type, [48000, 2, new ManualTime()])!;
    object? Call(string name, params object?[] values) => type.GetMethod(name)!.Invoke(playback, values);
    void Picture(int i) => Call("AddVideo", TimeSpan.FromMilliseconds(i * 20), TimeSpan.FromMilliseconds(20),
        new ScreenFrame(new byte[] { (byte)i, 0, 0, 0, 128, 128 }, 2, 2), null);
    int dropped = 48_000 / blockSamples;
    for (int i = 0; i < dropped + retained; i++)
        Call("AddAudio", TimeSpan.FromTicks((long)i * blockSamples * TimeSpan.TicksPerSecond / 48_000),
            Enumerable.Repeat((short)(i + 1), blockSamples * 2).ToArray());
    for (int i = 0; i < 64; i++) Picture(i);
    Check(Call("ReadVideo") is null && Call("ReadAudio", 0L, 960, false) is null,
        $"Started before 300 ms of retained overlap, block={blockSamples}");
    Picture(64);
    Check(Call("ReadVideo") is ScreenFrame first && first.Pixels.Span[0] == 50 &&
        Call("ReadAudio", 0L, 960, false) is ScreenAudioFrame pcm && pcm.Samples.Span[0] == dropped + 1,
        $"Expected {retained} retained PCM blocks of {blockSamples} samples");

    Call("Clear");
    for (int i = 0; i < 15; i++) Picture(i);
    Check(Call("ReadVideo") is null, "Reset retained queued PCM.");
    Call("AddAudio", TimeSpan.Zero, Enumerable.Repeat((short)-1, 14_400 * 2).ToArray());
    Check(Call("ReadAudio", 0L, 960, false) is ScreenAudioFrame fresh && fresh.Samples.Span[0] == -1 &&
        Call("ReadVideo") is ScreenFrame next && next.Pixels.Span[0] == 0, "Reset lost the new timeline.");
}
Console.WriteLine("PASS: PCM count and duration limits, 300 ms overlap boundary and reset");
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
