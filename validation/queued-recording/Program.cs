using System.Diagnostics;
using HaishinKit.Mixer;
using HaishinKit.Mixer.Audio;
using HaishinKit.Mixer.Video;
using HaishinKit.Mixer.Recording;
using HaishinKit.Codecs;
using HaishinKit.Streaming;

static void Require(bool test, string error) { if (!test) throw new IOException(error); }
static void Expect<T>(Action action) where T : Exception
{
    try { action(); throw new IOException("Expected " + typeof(T).Name); } catch (T) { }
}
await using (var recorder = new QueuedMediaRecording(160, 96))
    Expect<NotSupportedException>(() => recorder.Start("unused.mp4", new() { MaxBFrames = 2 },
        MediaRecordingContainer.Mp4, MediaRecordingTracks.AudioVideo));
await using (var recorder = new QueuedMediaRecording(160, 96))
{
    var aac = new MediaMixerEncoding(AudioCodec: AudioStreamCodec.AacRaw);
    foreach (var container in Enum.GetValues<MediaRecordingContainer>())
    {
        var limits = MediaRecordingCapabilities.GetOptions(container);
        foreach (var multi in new[]
        {
            aac with { VideoInputs = [new(3, 320, 180, 500_000)] },
            aac with { AudioMixTracks = [new(3, 96_000)] },
            aac with { VideoRenditions = [new(1, 300_000)] },
            aac with { AudioChannelTracks = [new(1, 0, 64_000)] }
        })
        {
            Require(!recorder.SupportsSettings(multi, container, MediaRecordingTracks.AudioVideo, out var rejection) &&
                !string.IsNullOrEmpty(rejection), $"Unexpected queued multitrack support for {container}");
            if (limits == null) continue;
            string path = Path.Combine(Path.GetTempPath(), $"queued-unsupported-{Guid.NewGuid():N}.mp4");
            await using var worker = new QueuedMediaRecording(160, 96);
            worker.Start(path, multi, container, MediaRecordingTracks.AudioVideo);
            await worker.StopAsync();
            Require(worker.LastError is NotSupportedException error && error.Message == rejection &&
                worker.FilePath == null && !File.Exists(path), $"Worker and preflight differ for {container}");
        }
        foreach (var tracks in Enum.GetValues<MediaRecordingTracks>())
        {
            bool expected = container switch
            {
                MediaRecordingContainer.MpegTransportStream => tracks == MediaRecordingTracks.AudioVideo,
                MediaRecordingContainer.Mp4 => true,
                MediaRecordingContainer.FragmentedMp4 => tracks != MediaRecordingTracks.Audio,
                _ => OperatingSystem.IsWindows() || (OperatingSystem.IsMacOSVersionAtLeast(27,2) && tracks != MediaRecordingTracks.Audio)
            };
            Require((limits?.Tracks.Contains(tracks) == true) == expected &&
                recorder.SupportsSettings(aac, container, tracks, out var reason) == expected &&
                (reason == null) == expected, $"Unexpected {container} track support for {tracks}");
        }
    }
    bool Supports(MediaMixerEncoding settings, MediaRecordingContainer container = MediaRecordingContainer.Mp4,
        MediaRecordingTracks tracks = MediaRecordingTracks.AudioVideo) => recorder.SupportsSettings(settings, container, tracks, out _);
    Require(!Supports(new()) && !Supports(aac with { MaxBFrames = 1 }) && !Supports(aac with { GopSize = 0 }) &&
        !Supports(aac with { AudioBitrate = 0 }) && !Supports(aac with { VideoBitrate = -1 }) &&
        !Supports(aac with { VideoCodec = VideoStreamCodec.Av1 }, MediaRecordingContainer.MpegTransportStream) &&
        Supports(new() { VideoCodec = VideoStreamCodec.HevcAnnexB }, MediaRecordingContainer.MpegTransportStream),
        "Invalid codec or encoding preflight");
    Require(Supports(new(AudioBitrate: 0), tracks: MediaRecordingTracks.Video) &&
        Supports(aac with { FrameRate = 0, MaxBFrames = 2, VideoCodec = VideoStreamCodec.Av1 }, tracks: MediaRecordingTracks.Audio),
        "Disabled tracks were validated");
    if (OperatingSystem.IsMacOSVersionAtLeast(27,2))
        Require(!Supports(aac with { GopSize = 30 }, MediaRecordingContainer.NativeMp4) &&
            !Supports(aac with { FrameRate = 241 }, MediaRecordingContainer.NativeMp4),
            "AVAssetWriter settings not validated");
    Require(!recorder.Running && recorder.LastError == null && recorder.FilePath == null, "Preflight changed recorder state");
    await using var highRate = new QueuedMediaRecording(160, 96, new(96_000, 1));
    Require(!highRate.SupportsSettings(aac, MediaRecordingContainer.Mp4, MediaRecordingTracks.Audio, out _) &&
        !highRate.SupportsSettings(aac, MediaRecordingContainer.FragmentedMp4, MediaRecordingTracks.AudioVideo, out _) &&
        highRate.SupportsSettings(aac, MediaRecordingContainer.Mp4, MediaRecordingTracks.Video, out _) &&
        !highRate.SupportsSettings(new(), MediaRecordingContainer.MpegTransportStream, MediaRecordingTracks.AudioVideo, out _) &&
        highRate.SupportsSettings(aac, MediaRecordingContainer.MpegTransportStream, MediaRecordingTracks.AudioVideo, out _),
        "Unexpected PCM restrictions");
}
Console.WriteLine("PASS: recording preflight, track isolation, native constraints and PCM limits");
var kotlin = MediaMixerEncoding.KotlinDefaults;
Require(kotlin is { VideoCodec: VideoStreamCodec.H264AnnexB, VideoBitrate: 640_000, FrameRate: 30,
    H264Profile: 66, GopSize: 60, AudioCodec: AudioStreamCodec.AacRaw, AudioBitrate: 96_000 },
    "Kotlin encoding defaults changed.");
Require(kotlin.H264Level == 32, "All desktop presets should request AVC level 3.2.");
Require(MediaMixerEncoding.CreateKotlinDefaultMixer() is
    { Width: 854, Height: 480, AudioFormat: { SampleRate: 48_000, Channels: 2 } }, "Invalid Kotlin canvas or default PCM.");
var monoMixer = MediaMixerEncoding.CreateKotlinDefaultMixer(audioFormat: KotlinCompatibilityProfile.AacMixerFormat);
Require(monoMixer.AudioFormat is { SampleRate: 44_100, Channels: 1 } &&
    KotlinCompatibilityProfile.AacEncoding == MediaMixerEncoding.KotlinAacLcDefaults &&
    KotlinCompatibilityProfile.AacEncoding == (kotlin with { AudioBitrate = 64_000 }),
    "Kotlin AAC-LC preset does not match its mixer.");
short[] mono = new short[2];
monoMixer.MixAudio([new AudioTrack(new short[] { 10, 30, 40, -20 }, 2)], mono, TimeSpan.Zero);
Require(mono is [20, 10], "Configured Kotlin mono mixer did not downmix stereo.");
Console.WriteLine("PASS: shared Kotlin mixer presets, H.264 level selection and 44.1 kHz mono PCM");

var format = new MixerAudioFormat(48000, 2);
var never = new TaskCompletionSource();
// Joining a 48 fps mixer after the second render can deliver 40 ms PCM before
// the 30 fps picture scheduled for 33.333 ms (rendered at 41.667 ms).
using (var queue = new MediaSendQueue(2, 2))
using (var timeout = new CancellationTokenSource())
{
    var start = TimeSpan.FromMilliseconds(40);
    var next = TimeSpan.FromTicks(2 * TimeSpan.TicksPerSecond / 30);
    queue.Audio(start, new short[2]);
    queue.Video(TimeSpan.FromTicks(TimeSpan.TicksPerSecond / 30), new byte[6]);
    queue.Audio(TimeSpan.FromMilliseconds(60), new short[2]);
    queue.Video(next, new byte[6]);
    queue.Drain();
    var sink = new Sink();
    queue.Send(sink, never.Task, format, timeout, TimeSpan.FromSeconds(2), _ => { });
    Require(sink.Times.SequenceEqual(new[] { TimeSpan.Zero, TimeSpan.Zero, TimeSpan.FromMilliseconds(20), next - start }),
        "Joining a mixed-rate stream produced a negative first PTS or shifted later timestamps");
}
using (var queue = new MediaSendQueue(2, 2))
using (var timeout = new CancellationTokenSource())
{
    byte[] frame = [81,81,81,81,128,128]; short[] pcm = [100,-100];
    queue.Video(TimeSpan.FromSeconds(12), frame); queue.Audio(TimeSpan.FromSeconds(12.02), pcm);
    Array.Clear(frame); Array.Clear(pcm); queue.Drain();
    var sink = new Sink();
    queue.Send(sink, never.Task, format, timeout, TimeSpan.FromSeconds(2), _ => { }, 4, 4);
    Require(sink.Frames.Count == 1 && sink.Frames[0].Length == 24 && sink.Frames[0][0] == 81 && sink.Frames[0][^1] == 128, "Owned input or resize changed");
    Require(sink.Audio.Single().SequenceEqual(new short[]{100,-100}), "Audio input was retained");
    Require(sink.Times.SequenceEqual(new[]{TimeSpan.Zero,TimeSpan.FromMilliseconds(20)}), "Queue origin normalization changed");
}
using (var queue = new MediaSendQueue(2,2))
using (var timeout = new CancellationTokenSource())
{
    queue.Video(TimeSpan.Zero,new byte[6]); queue.Stop();
    var sink = new Sink(); queue.Send(sink,never.Task,format,timeout,TimeSpan.FromSeconds(2),_=>{});
    Require(sink.Frames.Count == 0,"Immediate stop sent backlog");
}
using (var queue = new MediaSendQueue(2,2))
using (var timeout = new CancellationTokenSource())
{
    queue.Video(TimeSpan.Zero,new byte[6]); queue.Drain(); queue.Stop();
    var sink = new Sink(); queue.Send(sink,never.Task,format,timeout,TimeSpan.FromSeconds(2),_=>{});
    Require(sink.Frames.Count == 0,"Stop after Drain sent pending backlog");
}
using (var queue = new MediaSendQueue(2,2,2))
using (var timeout = new CancellationTokenSource())
{
    for(int i=0;i<3;i++)queue.Video(TimeSpan.Zero,new byte[6]);
    queue.Drain(); queue.Stop(); // Explicit stop must not mask the overload diagnostic.
    Expect<IOException>(()=>queue.Send(new Sink(),never.Task,format,timeout,TimeSpan.FromSeconds(2),_=>{}));
    Require(timeout.IsCancellationRequested,"Overflow did not cancel deadline");
}
using (var queue = new MediaSendQueue(2,2))
using (var timeout = new CancellationTokenSource())
{
    queue.Video(TimeSpan.Zero,new byte[6]); queue.Drain();
    Expect<IOException>(()=>queue.Send(new Sink(),Task.CompletedTask,format,timeout,TimeSpan.FromSeconds(2),_=>{}));
}
using (var queue = new MediaSendQueue(2,2))
using (var timeout = new CancellationTokenSource())
{
    var image = new byte[6];image[0]=42;
    VideoLayer[] layers=[new(image,2,2,0,0,2,2)];queue.VideoHlg(TimeSpan.Zero,layers);layers[0]=default;queue.Drain();
    bool transformed=false;
    queue.Send(new Sink(),never.Task,format,timeout,TimeSpan.FromSeconds(2),_=>{},transform: scene=> { transformed=scene[0].Pixels.Span[0]==42;return image; });
    Require(transformed,"Queued layer array was retained or transform not invoked");
}
using (var queue = new MediaSendQueue(2,2,4))
using (var timeout = new CancellationTokenSource())
using (var entered = new ManualResetEventSlim())
using (var release = new ManualResetEventSlim())
{
    queue.Video(TimeSpan.Zero,new byte[6]);
    var sender=Task.Run(()=>{try { queue.Send(new BlockingSink(entered,release),never.Task,format,timeout,TimeSpan.FromSeconds(3),_=>{}); return false; } catch(IOException) { return true; }});
    Require(entered.Wait(TimeSpan.FromSeconds(2)),"Sender did not enter blocked consumer");
    await Task.Run(()=>{for(int i=0;i<20;i++)queue.Video(TimeSpan.Zero,new byte[6]);}).WaitAsync(TimeSpan.FromSeconds(2));
    Require(!release.IsSet,"Producer writes required a consumer release");release.Set();
    Require(await sender,"Blocked consumer overflow did not fail independently");
}
Console.WriteLine("PASS: SDK queue copies video/PCM, normalizes origin, resizes, drains/stops, overrides Drain with Stop, preserves overflow diagnostics and transform layers");

string output = Path.GetFullPath(args.FirstOrDefault() ?? Path.Combine(Path.GetTempPath(),"sdk-recording-"+Guid.NewGuid().ToString("N")));
Directory.CreateDirectory(output);
var publication = new StreamPublishFormat(new(VideoStreamCodec.H264AnnexB,160,96,30, new byte[]{0,0,0,1,0x67,66,0,30,0x80,0,0,0,1,0x68,0x80}),
    new(AudioStreamCodec.AacRaw,48000,2,new byte[]{0x11,0x90}));
var frameSample = new StreamSample(new byte[]{0,0,0,1,0x65,0x80},TimeSpan.Zero){IsKeyFrame=true};
var collision = Path.Combine(output,"preserved.mp4"); await File.WriteAllBytesAsync(collision,[7,8,9]);
using(var recording=new FragmentedMp4Recording(collision,true))
    Expect<IOException>(()=>recording.PublishAsync(publication,CancellationToken.None).GetAwaiter().GetResult());
Require((await File.ReadAllBytesAsync(collision)).SequenceEqual(new byte[]{7,8,9}),"Existing MP4 overwritten");
var empty = Path.Combine(output,"empty.mp4");
using(var recording=new FragmentedMp4Recording(empty,true)) await recording.PublishAsync(publication,CancellationToken.None);
Require(!File.Exists(empty),"Empty MP4 published");
var atomic = Path.Combine(output,"atomic.mp4");
using(var recording=new FragmentedMp4Recording(atomic,true))
{
    await recording.PublishAsync(publication,CancellationToken.None);
    byte[] audio=[1,2,3,4];await recording.SendAudioAsync(new(audio,TimeSpan.Zero),CancellationToken.None);Array.Clear(audio);
    await recording.SendVideoAsync(frameSample,CancellationToken.None);
    Require(!File.Exists(atomic),"MP4 appeared before successful close");
    await recording.CloseAsync(CancellationToken.None);
    Require(recording.Saved,"Healthy fMP4 not published");
    Expect<InvalidOperationException>(()=>recording.SendVideoAsync(frameSample,CancellationToken.None).GetAwaiter().GetResult());
}
var bytes=await File.ReadAllBytesAsync(atomic);
Require(bytes.AsSpan().IndexOf(new byte[]{1,2,3,4})>=0,"Early audio was not independently owned");
var racing = Path.Combine(output,"race.mp4");
using(var recording=new FragmentedMp4Recording(racing,false))
{
    await recording.PublishAsync(publication,CancellationToken.None);await recording.SendVideoAsync(frameSample,CancellationToken.None);
    await File.WriteAllBytesAsync(racing,[42]);Expect<IOException>(()=>recording.CloseAsync(CancellationToken.None).GetAwaiter().GetResult());
    Require(!recording.Saved,"Collision reported as saved");
}
Require((await File.ReadAllBytesAsync(racing)).SequenceEqual(new byte[]{42}),"Finalization overwrote a competing destination");
Require(!Directory.EnumerateFiles(output,"*.tmp").Any(),"Staging file leaked");
Console.WriteLine("PASS: public fMP4 session owns early audio, stages atomically, rejects existing/competing files, cleans empty stages and enforces lifecycle");
var fakeVideo = new VideoCodecRegistry(); fakeVideo.RegisterEncoder(new FakeVideoFactory(publication.Video.DecoderConfiguration.ToArray()));
var fakeAudio = new AudioCodecRegistry(); fakeAudio.RegisterEncoder(new FakeAudioFactory());
await using (var queued = new QueuedMediaRecording(160,96,videoRegistry:fakeVideo,audioRegistry:fakeAudio))
{
    queued.Start(collision,new MediaMixerEncoding(AudioCodec:AudioStreamCodec.AacRaw),MediaRecordingContainer.FragmentedMp4);
    await queued.Completion.WaitAsync(TimeSpan.FromSeconds(3));
    Require(queued.LastError is IOException && queued.FilePath==null,"Failed recording claimed an existing file");
    var fakePath=Path.Combine(output,"queued-fake.mp4");
    queued.Start(fakePath,new MediaMixerEncoding(AudioCodec:AudioStreamCodec.AacRaw),MediaRecordingContainer.FragmentedMp4);
    for(int i=0;i<100 && queued.Seconds<0 && queued.Running;i++){queued.Video(TimeSpan.FromMilliseconds(i*10),new byte[160*96*3/2]);await Task.Delay(10);}
    await queued.StopAsync();
    Require(queued.LastError==null && !queued.TooShort && queued.FilePath==fakePath,"Reusable queued recorder failed healthy second session");
    var racePath=Path.Combine(output,"queued-race.mp4");
    queued.Start(racePath,new MediaMixerEncoding(AudioCodec:AudioStreamCodec.AacRaw),MediaRecordingContainer.FragmentedMp4);
    for(int i=0;i<100 && queued.Seconds<0 && queued.Running;i++){queued.Video(TimeSpan.FromMilliseconds(i*10),new byte[160*96*3/2]);await Task.Delay(10);}
    await File.WriteAllBytesAsync(racePath,[88]);await queued.StopAsync();
    Require(queued.LastError is IOException && queued.FilePath==null && (await File.ReadAllBytesAsync(racePath)).SequenceEqual(new byte[]{88}),"Failed finalization claimed or replaced a competing destination");
}
static async Task Ready(QueuedMediaRecording recorder)
{
    using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    while (!recorder.AcceptingInput && recorder.Running) await Task.Delay(5, wait.Token);
    Require(recorder.AcceptingInput, "Recorder failed to start: " + recorder.LastError);
}
var options = new MediaMixerEncoding(AudioCodec: AudioStreamCodec.AacRaw);
// Registered providers can return AAC-LC at ADTS index 12, outside the built-in routes.
var customAudio = new AudioCodecRegistry();
customAudio.RegisterEncoder(new FakeAudioFactory(new(AudioStreamCodec.AacRaw, 7350, 1, new byte[] { 0x16, 0x08 })));
await using (var custom = new QueuedMediaRecording(160, 96, new(7350, 1), fakeVideo, customAudio))
{
    Require(!custom.SupportsSettings(options, MediaRecordingContainer.Mp4, MediaRecordingTracks.AudioVideo, out _),
        "The flat MP4 parser cannot accept AAC index 12.");
    foreach (var container in new[] { MediaRecordingContainer.MpegTransportStream, MediaRecordingContainer.FragmentedMp4 })
    {
        bool supported = custom.SupportsSettings(options, container, MediaRecordingTracks.AudioVideo, out var reason);
        var destination = Path.Combine(output, $"custom-{container}." +
            (container == MediaRecordingContainer.MpegTransportStream ? "ts" : "mp4"));
        custom.Start(destination, options, container);
        await Ready(custom);
        custom.Video(TimeSpan.Zero, new byte[160 * 96 * 3 / 2]);
        custom.Audio(TimeSpan.Zero, new short[1024]);
        await custom.StopAsync();
        Require(supported && custom.LastError == null && custom.FilePath == destination && new FileInfo(destination).Length > 0,
            $"Custom AAC rejected by {container}: {reason} {custom.LastError}");
    }
}
Console.WriteLine("PASS: custom 7350 Hz mono AAC recording and container limits");
var disabled = new DisabledFactory();
var noVideo = new VideoCodecRegistry();
var noAudio = new AudioCodecRegistry();
noVideo.RegisterEncoder(disabled);
noAudio.RegisterEncoder(disabled);
await using (var audioOnly = new QueuedMediaRecording(160, 96, videoRegistry: noVideo, audioRegistry: fakeAudio))
{
    var file = Path.Combine(output, "audio-only.mp4");
    audioOnly.Start(file, options, MediaRecordingContainer.Mp4, MediaRecordingTracks.Audio);
    await Ready(audioOnly);
    audioOnly.Video(TimeSpan.Zero, []); // An unselected track must never be enqueued.
    audioOnly.Audio(TimeSpan.FromSeconds(10), new short[2048]);
    audioOnly.Audio(TimeSpan.FromSeconds(11), new short[2048]);
    await audioOnly.StopAsync();
    Require(audioOnly.LastError == null && audioOnly.FilePath == file && !audioOnly.TooShort &&
        audioOnly.Seconds == 1 && !audioOnly.AcceptingInput, "Audio-only recording or clock failed: " + audioOnly.LastError);
    Expect<NotSupportedException>(() => audioOnly.Start(file, options, MediaRecordingContainer.FragmentedMp4, MediaRecordingTracks.Audio));
    Expect<NotSupportedException>(() => audioOnly.Start(file, options, MediaRecordingContainer.MpegTransportStream, MediaRecordingTracks.Video));
    Expect<ArgumentOutOfRangeException>(() => audioOnly.Start(file, options, MediaRecordingContainer.Mp4, (MediaRecordingTracks)0));
}
foreach (var container in new[] { MediaRecordingContainer.Mp4, MediaRecordingContainer.FragmentedMp4 })
{
    await using var videoOnly = new QueuedMediaRecording(160, 96, videoRegistry: fakeVideo, audioRegistry: noAudio);
    var file = Path.Combine(output, $"track-{container}.mp4");
    videoOnly.Start(file, options, container, includeAudio: false);
    await Ready(videoOnly);
    videoOnly.Audio(TimeSpan.Zero, new short[1]);
    videoOnly.Video(TimeSpan.FromSeconds(12), new byte[160 * 96 * 3 / 2]);
    await videoOnly.StopAsync();
    Require(videoOnly.LastError == null && videoOnly.Seconds == 0 && videoOnly.FilePath == file, "Video-only recording failed: " + videoOnly.LastError);

    await using var failure = new QueuedMediaRecording(160, 96, videoRegistry: fakeVideo, audioRegistry: fakeAudio);
    string path = Path.Combine(output, $"aborted-{container}.mp4");
    failure.Start(path, options, container);
    await Ready(failure);
    failure.Video(TimeSpan.Zero, new byte[160 * 96 * 3 / 2]);
    failure.Audio(TimeSpan.Zero, new short[2048]);
    failure.Audio(TimeSpan.FromMilliseconds(22), new short[1]); // Invalid stereo PCM after valid samples.
    await failure.StopAsync();
    Require(failure.LastError is ArgumentException && failure.FilePath == null && !File.Exists(path) &&
        !Directory.EnumerateFiles(output, "*.tmp").Any(), "Failed worker published an MP4 or leaked its stage: " + failure.LastError);
}
Console.WriteLine("PASS: single-track isolation, audio clock, immediate stop after input and failed output cleanup");
var disposedRecorder = new QueuedMediaRecording(160,96);
await disposedRecorder.DisposeAsync(); await disposedRecorder.DisposeAsync();
Expect<ObjectDisposedException>(()=>disposedRecorder.Start(Path.Combine(output,"disposed.mp4"),new MediaMixerEncoding()));
Console.WriteLine("PASS: queued recorder reuses explicit codec registries, isolates startup errors, preserves finalization ownership and rejects Start after disposal");
if(!args.Contains("--native")) return;
var cases = new List<(string, MediaRecordingContainer, AudioStreamCodec, bool)>
{
    ("aac.mp4",MediaRecordingContainer.FragmentedMp4,AudioStreamCodec.AacRaw,true),
    ("opus.ts",MediaRecordingContainer.MpegTransportStream,AudioStreamCodec.Opus,true),
    ("video-only.mp4",MediaRecordingContainer.FragmentedMp4,AudioStreamCodec.Opus,false),
    ("flat.mp4",MediaRecordingContainer.Mp4,AudioStreamCodec.AacRaw,true)
};
if (args.Contains("--native-mp4")) cases.Add(("native.mp4",MediaRecordingContainer.NativeMp4,AudioStreamCodec.AacRaw,true));
foreach(var item in cases)
{
    string path=Path.Combine(output,item.Item1);
    await using var recording=new QueuedMediaRecording(160,96);
    var settings = new MediaMixerEncoding(30, 400000, 128000, item.Item3)
        { GopSize = item.Item2 == MediaRecordingContainer.NativeMp4 ? null : 30u };
    var selected = item.Item4 ? MediaRecordingTracks.AudioVideo : MediaRecordingTracks.Video;
    Require(recording.SupportsSettings(settings, item.Item2, selected, out var reason), reason ?? "Preflight failed");
    recording.Start(path, settings, item.Item2, item.Item4);
    await Ready(recording);
    var image=Enumerable.Repeat((byte)128,160*96*3/2).ToArray();
    for(int block=0;block<160 && recording.Running;block++)
    {
        var time=TimeSpan.FromMilliseconds(block*20);
        if(block%5 is 0 or 2 or 4)recording.Video(time,image);
        var pcm=new short[1920];for(int i=0;i<960;i++){pcm[i*2]=(short)(6000*Math.Sin(2*Math.PI*440*(block*960+i)/48000));pcm[i*2+1]=(short)(6000*Math.Sin(2*Math.PI*880*(block*960+i)/48000));}
        recording.Audio(time,pcm);await Task.Delay(20);
    }
    await recording.StopAsync();
    Require(recording.LastError==null && !recording.TooShort && recording.FilePath==path && new FileInfo(path).Length>1000,
        "Queued recording failed: "+recording.LastError);
    Console.WriteLine("PASS: SDK queued recording "+item.Item1+" independent worker, media and successful drain");
}

sealed class DisabledFactory : IVideoEncoderFactory, IAudioEncoderFactory
{
    public string Identifier => "disabled-track";
    IReadOnlyCollection<VideoStreamCodec> IVideoEncoderFactory.Codecs => [VideoStreamCodec.H264AnnexB];
    IReadOnlyCollection<AudioStreamCodec> IAudioEncoderFactory.Codecs => [AudioStreamCodec.AacRaw];
    public bool IsAvailable(VideoStreamCodec codec, VideoEncoderSettings settings) => throw new IOException("Disabled video probed");
    public bool IsAvailable(AudioStreamCodec codec, AudioEncoderSettings settings) => throw new IOException("Disabled audio probed");
    public IVideoEncoder Create(VideoStreamCodec codec, VideoEncoderSettings settings) => throw new IOException("Disabled video opened");
    public IAudioEncoder Create(AudioStreamCodec codec, AudioEncoderSettings settings) => throw new IOException("Disabled audio opened");
}
sealed class Sink : IFormattedMediaMixerOutput
{
    public readonly List<byte[]> Frames=[];public readonly List<short[]> Audio=[];public readonly List<TimeSpan> Times=[];
    public void OnVideo(TimeSpan time,ReadOnlySpan<byte> pixels,int width,int height){Frames.Add(pixels.ToArray());Times.Add(time);}
    public void OnAudio(TimeSpan time,ReadOnlySpan<short> pcm,MixerAudioFormat format){Audio.Add(pcm.ToArray());Times.Add(time);}
}

sealed class BlockingSink(ManualResetEventSlim entered,ManualResetEventSlim release) : IFormattedMediaMixerOutput
{
    public void OnVideo(TimeSpan time,ReadOnlySpan<byte> pixels,int width,int height){entered.Set();release.Wait();}
    public void OnAudio(TimeSpan time,ReadOnlySpan<short> pcm,MixerAudioFormat format){}
}
sealed class FakeVideoFactory(byte[] header) : IVideoEncoderFactory
{
    public string Identifier=>"queued-test-video";public IReadOnlyCollection<VideoStreamCodec> Codecs=>[VideoStreamCodec.H264AnnexB];
    public bool IsAvailable(VideoStreamCodec codec,VideoEncoderSettings settings)=>true;
    public IVideoEncoder Create(VideoStreamCodec codec,VideoEncoderSettings settings)=>new FakeVideo(header);
}
sealed class FakeVideo(byte[] header) : IVideoEncoder
{
    public byte[] ReadSequenceHeader()=>header;public int SetTargetBitrate(int value)=>value;public void RequestKeyFrame(){}public void Dispose(){}
    public IReadOnlyList<EncodedSample> Encode(ReadOnlySpan<byte> frame,long time,long duration)=>[new(new byte[]{0,0,0,1,0x65,0x80},time){IsKeyFrame=true,DecodeTimestamp=time}];
    public IReadOnlyList<EncodedSample> Drain()=>[];
}
sealed class FakeAudioFactory(AudioStreamFormat? format = null) : IAudioEncoderFactory
{
    public string Identifier=>"queued-test-audio";public IReadOnlyCollection<AudioStreamCodec> Codecs=>[AudioStreamCodec.AacRaw];
    public bool IsAvailable(AudioStreamCodec codec,AudioEncoderSettings settings)=>true;public IAudioEncoder Create(AudioStreamCodec codec,AudioEncoderSettings settings)=>new FakeAudio(format);
}
sealed class FakeAudio(AudioStreamFormat? format) : IAudioEncoder
{
    public int SamplesPerFrame=>1024;public int Lookahead=>0;public AudioStreamFormat GetStreamFormat()=>format ?? new(AudioStreamCodec.AacRaw,48000,2,new byte[]{0x11,0x90});
    public byte[] Encode(ReadOnlySpan<short> pcm)=>[1,2,3,4];public void Dispose(){}
}
