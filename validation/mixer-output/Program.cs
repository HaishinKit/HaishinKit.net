using HaishinKit.Mixer.Audio;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Codecs;
using HaishinKit.Mixer;
using HaishinKit.Mixer.Recording;
using HaishinKit.Streaming;

var avc = VideoStreamCodec.H264AnnexB;
var options = new VideoEncoderSettings(640, 360, 30, 1_800_000) { GopSize = 60 };
// A Windows-targeted build on a non-Windows host has no native SDR encoder candidates.
#if WINDOWS
string[] order = OperatingSystem.IsWindows() ? ["media-foundation", "nvenc", "vulkan"] : [];
#else
string[] order = OperatingSystem.IsLinux() ? ["vaapi", "nvenc", "vulkan"] : OperatingSystem.IsMacOS() ? ["video-toolbox"] : [];
#endif
Check(CodecCapabilities.GetPublishingHardware(avc, options).SequenceEqual(order));
Check(!CodecCapabilities.GetPublishingHardware(avc, options, hlg: true).Any());
Check(!CodecCapabilities.GetPublishingHardware(avc, options with { MaxBFrames = 1 }).Any());
Check(!CodecCapabilities.GetPublishingHardware(VideoStreamCodec.HevcAnnexB, options, hlg: true).Contains("x265"));

if (args is ["--automatic" or "--fallback" or "--standard" or "--automatic-tracks" or "--fallback-tracks"])
{
    // Run each scenario in a fresh process. Reject only the first native lookup,
    // leaving the standard VideoToolbox route available after a hardware failure.
    if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("Run with libhkvt on macOS.");
    bool reject = args[0] is "--fallback" or "--fallback-tracks";
    int faults = 0;
    if (reject)
        System.Runtime.InteropServices.NativeLibrary.SetDllImportResolver(typeof(CodecCapabilities).Assembly,
            (name, _, _) => name == "hkvt" && Interlocked.Increment(ref faults) == 1
                ? throw new DllNotFoundException("Test hardware initialization failure") : IntPtr.Zero);
#if !WINDOWS
    if (args[0] is "--automatic-tracks" or "--fallback-tracks")
    {
        AutomaticTrackChecks.Run(reject);
        return;
    }
#endif
    var source = new MediaMixer(640, 360, null, new MixerAudioFormat(48_000, 1));
    if (args[0] == "--automatic")
    {
        Check(CodecCapabilities.ProbePublishingEncoder(avc, options, false, out var selected, out var failures).Available &&
            selected == "video-toolbox" && failures.Count == 0);
        Check(CodecCapabilities.ProbePublishingEncoder(VideoStreamCodec.HevcAnnexB, options, true, out selected).Available &&
            selected == "video-toolbox");
    }
    var capture = new CaptureSession();
    var audio = new AudioCodecRegistry();
    audio.RegisterEncoder(new TestAudioFactory());
    int connections = 0;
    var encoding = new MediaMixerEncoding { PreferHardware = args[0] != "--standard" };
    using (var live = MediaMixerOutput.StartPublishing(source, () =>
    {
        Check(!reject || faults > 0);
        connections++;
        return capture;
    }, encoding, default, audioRegistry: audio))
    {
        Check(live.SelectedVideoHardware == (args[0] == "--automatic" ? "video-toolbox" : null));
        Check(args[0] switch
        {
            "--automatic" => live.VideoEncoderSelection is { Backend: "video-toolbox", Hlg: false, Failures.Count: 0 },
            "--fallback" => live.VideoEncoderSelection is { Backend: null, Failures:
                [{ Backend: "video-toolbox", Reason: GpuVideoFailure.LibraryMissing }] },
            _ => live.VideoEncoderSelection == null
        });
        Check(capture.Video.Count == 0);
        if (args[0] == "--automatic")
            Check(capture.Format is { Video.DecoderConfiguration.IsEmpty: false });
        var pixels = new byte[source.VideoFrameBytes];
        for (int i = 0; i < 4; i++) source.MixVideo([], pixels, TimeSpan.FromMilliseconds(34 * i));
    }
    Check(connections == 1 && capture.Video.Count == 4 && capture.Video[0].IsKeyFrame == true);
    Console.WriteLine($"PASS {args[0]}: one connection and four live frames");
    return;
}

if (args is ["--vulkan-renditions"]) { GpuRenditions.Vulkan(); return; }
if (args is ["--vulkan-video-renditions"]) { GpuRenditions.VulkanVideo(); return; }
#if !WINDOWS
if (args is ["--metal-renditions"]) { GpuRenditions.Metal(); return; }
#endif
GpuRenditions.Fallback();

// The same ID may name separate video and audio inputs. Neither shares the program's buffers.
{
    var stereo = new MixerAudioFormat(48_000, 2);
    var source = new MediaMixer(160, 96, null, stereo);
    var videos = new VideoCodecRegistry();
    var sounds = new AudioCodecRegistry();
    var visual = new TestVideoFactory();
    var sound = new TestAudioFactory();
    videos.RegisterEncoder(visual);
    sounds.RegisterEncoder(sound);
    var sink = new CaptureSession();
    var settings = new MediaMixerEncoding
    {
        VideoInputs = [new(3, 80, 48, 400_000)],
        AudioMixTracks = [new(3, 96_000, "eng")],
        TrackFailurePolicy = AdditionalTrackFailurePolicy.DisableFailedTrack
    };
    MediaMixerOutput OpenRoutes(MediaMixerEncoding setup) =>
        MediaMixerOutput.StartPublishing(source, () => sink, setup, default, videos, sounds);
    Expect<ArgumentException>(() => OpenRoutes(settings with { VideoRenditions = [new(3, 100000)] }));
    Expect<ArgumentException>(() => OpenRoutes(settings with { AudioChannelTracks = [new(3, 0, 64000)] }));
    var pixels = new byte[80 * 48 * 3 / 2];
    var block = new short[1920];
    var time = TimeSpan.FromSeconds(2);
    using (var live = OpenRoutes(settings))
    {
        Check(live.AcceptsAudioTrack(3) && live.AcceptsVideoTrack(3) && !live.AcceptsVideoTrack(1));
        Check(sink.Format!.AdditionalVideoTracks is [{ SimulcastOf: null, Format.Width: 80 }]);
        Check(sink.Format.AdditionalAudioTracks is [{ Format.Channels: 2, Language: "eng" }]);
        Expect<ArgumentException>(() => live.OnVideoTrack(3, time, pixels, 160, 96));
        Expect<ArgumentOutOfRangeException>(() => live.RequestKeyFrame(5));
        live.RequestKeyFrame(3);
        Check(visual.Last.KeyFrame && !visual.Created[^2].KeyFrame);
        Check(live.SetTargetBitrate(3, 350000) == 350000);
        live.OnVideoTrack(3, time, pixels, 80, 48);
        live.OnAudioTrack(3, time, [11, 12], stereo);
        ((IFormattedMediaMixerOutput)live).OnAudio(default, block, stereo);
        live.OnAudioTrack(3, time + TimeSpan.FromTicks(208), block.AsSpan(2), stereo);
        Check(sound.Last.Blocks.Single()[1] == 12 && sink.Audio[1].PresentationTime == time);
        var snapshot = live.Session.GetTrackStatistics(true);
        Check(snapshot is [{ Units: 0 }, { TrackId: 3, Units: 1, Bytes: 2, TargetBitrate: 350000, UnitsPerSecond: > 0 },
            { Units: 1 }, { IsVideo: false, TrackId: 3, Units: 1 }]);
        Check(live.GetTrackStatistics()[1].BitsPerSecond == 0);
        visual.Last.OnEncode = () => throw new InvalidDataException("Do not expose exception messages");
        sound.Last.OnEncode = () =>
        {
            sound.Last.TimingUnavailable = true;
            throw new InvalidOperationException();
        };
        live.OnVideoTrack(3, time, pixels, 80, 48);
        live.OnAudioTrack(3, time, block, stereo);
        Check(!live.AcceptsVideoTrack(3) && !live.AcceptsAudioTrack(3));
        // A queued input can arrive after the bus stops.
        live.OnAudioTrack(3, time + TimeSpan.FromMilliseconds(20), block, stereo);
        ((IMediaMixerOutput)live).OnVideo(time, new byte[source.VideoFrameBytes], 160, 96);
        ((IFormattedMediaMixerOutput)live).OnAudio(time, block, stereo);
        Check(live.GetTrackStatistics() is [{ Units: 1 }, { Dropped: 1, Failure: "InvalidDataException" },
            { Units: >= 2 }, { Dropped: 2, Failure: "InvalidOperationException" }]);
    }
    Check(!visual.Last.Drained && visual.Last.Disposed && sound.Last.Disposed);
    sink = new CaptureSession { RejectVideo = true };
    using (var live = OpenRoutes(settings))
        Expect<IOException>(() => live.OnVideoTrack(3, time, pixels, 80, 48));
    sink = new CaptureSession();
    using (var live = OpenRoutes(settings with { TrackFailurePolicy = AdditionalTrackFailurePolicy.StopPublication }))
    {
        visual.Last.OnEncode = () => throw new IOException();
        Expect<IOException>(() => live.OnVideoTrack(3, time, pixels, 80, 48));
    }
    Console.WriteLine("PASS independent tracks, audio clocks, controls, statistics and encoder failure isolation");
}

// A stereo program plus two renditions and a mono right-channel soundtrack.
{
    var source = new MediaMixer(162, 98, null, new MixerAudioFormat(48_000, 2));
    var videos = new VideoCodecRegistry();
    var sounds = new AudioCodecRegistry();
    var visual = new TestVideoFactory();
    var sound = new TestAudioFactory();
    videos.RegisterEncoder(visual);
    sounds.RegisterEncoder(sound);
    var sink = new CaptureSession();
    var multi = new MediaMixerEncoding
    {
        VideoRenditions = [new(7, 500_000), new(23, 180_000)],
        AudioChannelTracks = [new(7, 1, 64_000, "jpn")]
    };
    MediaMixerOutput Open(MediaMixerEncoding settings) =>
        MediaMixerOutput.StartPublishing(source, () => sink, settings, default, videos, sounds);
    Expect<NotSupportedException>(() => Open(multi with { MaxBFrames = 1 }));
    Expect<ArgumentException>(() => Open(multi with { AudioChannelTracks = [new(7, 2, 64_000)] }));
    Check(visual.Last.Disposed && sound.Last.Disposed && sink.Format == null);
    using (var live = Open(multi))
    {
        var format = sink.Format!;
        Check(format.AdditionalVideoTracks is [{ TrackId: 7, Format.Width: 80, Format.Height: 48, SimulcastOf: 0 },
            { TrackId: 23, Format.Width: 40, Format.Height: 24, SimulcastOf: 0 }]);
        Check(format.Audio.Channels == 2 && format.AdditionalAudioTracks is [{ TrackId: 7, Language: "jpn", Format.Channels: 1 }]);
        var track = format.AdditionalVideoTracks[0];
        foreach (var wrong in new VideoTrackFormat[][] { [track, track], [track with { TrackId = 0 }],
            [track with { SimulcastOf = 8 }], [track with { SimulcastOf = 7 }] })
            Expect<ArgumentException>(() => (format with { AdditionalVideoTracks = wrong }).ValidateTracks());
        Expect<ArgumentException>(() => (format with { AdditionalAudioTracks = [new(2, format.Audio, Language: "ja")] }).ValidateTracks());
        Expect<ArgumentException>(() => live.Session.SendAudioAsync(new(default, default) { TrackId = 23 }, default).GetAwaiter().GetResult());
        live.RequestKeyFrame();
        visual.Last.CapturePixels = true;
        var image = new byte[source.VideoFrameBytes];
        image.AsSpan(0, 162 * 98).Fill(64);
        for (int i = 162 * 98; i < image.Length; i += 2) { image[i] = 55; image[i + 1] = 155; }
        ((IMediaMixerOutput)live).OnVideo(TimeSpan.Zero, image, 162, 98);
        Check(visual.Last.Pixels is { Length: 1440 } yuv && yuv[0] == 64 && yuv[^2] == 55 && yuv[^1] == 155);
        short[] pcm = new short[2 * 960];
        for (int i = 0; i < pcm.Length; i += 2) { pcm[i] = 111; pcm[i + 1] = -222; }
        ((IFormattedMediaMixerOutput)live).OnAudio(TimeSpan.Zero, pcm, new(48_000, 2));
        Check(sound.Last.Blocks.Single().All(x => x == -222));
        Check(sink.Video is [{ TrackId: 0 }, { TrackId: 7 }, { TrackId: 23 }] && sink.Video.All(v => v.IsKeyFrame));
        Check(sink.Audio is [{ TrackId: 0 }, { TrackId: 7 }] && sink.Audio[0].PresentationTime == sink.Audio[1].PresentationTime);
    }
    Check(sink.Video.Count == 6 && sink.Audio.Count == 4 && visual.Last.Drained && sound.Last.Disposed);
    sink = new CaptureSession();
    visual.Created.Clear();
    var failing = Open(multi);
    visual.Created[0].RejectKeyFrame = true;
    Expect<NotSupportedException>(failing.RequestKeyFrame);
    typeof(MediaMixerOutput).GetMethod("RequestKeyFrames",
        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(failing, [true]);
    Check(visual.Created is [{ KeyFrame: false }, { KeyFrame: true }, { KeyFrame: true }]);
    visual.Created[1].FailDispose = true;
    Expect<IOException>(failing.Dispose);
    Check(visual.Created.All(item => item.Disposed) && sound.Last.Disposed && sink.Disposed);
    sink = new CaptureSession();
    visual.Created.Clear();
    using (var isolated = Open(multi with { TrackFailurePolicy = AdditionalTrackFailurePolicy.DisableFailedTrack }))
    {
        visual.Created[1].FailKeyFrame = true;
        Expect<IOException>(() => isolated.RequestKeyFrame(7));
        typeof(MediaMixerOutput).GetMethod("RequestKeyFrames",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(isolated, [true]);
        Check(visual.Created is [{ KeyFrame: true }, { KeyFrame: false }, { KeyFrame: true }]);
        Check(isolated.GetTrackStatistics()[1] is { Failure: "IOException", Dropped: 0 });
        ((IMediaMixerOutput)isolated).OnVideo(default, new byte[source.VideoFrameBytes], 162, 98);
        Check(sink.Video is [{ TrackId: 0 }, { TrackId: 23 }]);
        Check(isolated.GetTrackStatistics()[1].Dropped == 1);
    }
    sink = new CaptureSession();
    visual.Created.Clear();
    using (var timed = Open(multi with { TrackFailurePolicy = AdditionalTrackFailurePolicy.DisableFailedTrack }))
    {
        // Simulate a Media Foundation input timeout without waiting for a hardware event.
        visual.Created[1].OnEncode = () => throw new TimeoutException();
        var image = new byte[source.VideoFrameBytes];
        for (int i = 0; i < 2; i++)
            ((IMediaMixerOutput)timed).OnVideo(TimeSpan.FromMilliseconds(i * 33), image, 162, 98);
        Check(timed.GetTrackStatistics() is [{ Units: 2 }, { Failure: "TimeoutException", Dropped: 2 },
            { Units: 2 }, ..]);
    }
    Check(!visual.Created[1].Drained && visual.Created[2].Drained);
    Console.WriteLine("PASS mixer multitrack validation, scaling, channel split, PLI, timeout isolation, drain and cleanup failures");
}

var videoRegistry = new VideoCodecRegistry();
var audioRegistry = new AudioCodecRegistry();
var videoFactory = new TestVideoFactory();
var audioFactory = new TestAudioFactory();
videoRegistry.RegisterEncoder(videoFactory);
audioRegistry.RegisterEncoder(audioFactory);
var mixer = new MediaMixer(160, 96, null, new MixerAudioFormat(48_000, 1));
var surface = new byte[mixer.VideoFrameBytes];
var session = new CaptureSession();
MediaMixerOutput Start(CancellationToken cancellation = default) => MediaMixerOutput.StartPublishing(mixer, () => session,
    new MediaMixerEncoding { GopSize = 30, H264Profile = 100, H264Level = 32 }, cancellation, videoRegistry: videoRegistry, audioRegistry: audioRegistry);

void MixAudio(int samples, short value, int start)
{
    short[] data = new short[samples];
    Array.Fill(data, value);
    mixer.MixAudio([new AudioTrack(data, 1)], new short[samples], TimeSpan.FromMilliseconds(start));
}

using (var output = Start())
{
    Check(output.SelectedVideoHardware == null && output.VideoEncoderSelection == null); // User registration wins.
    Check(session.Format is { Video: { Width: 160, Height: 96, FrameRate: 30 }, Audio: { Channels: 1 } });
    Check(videoFactory.Settings is { GopSize: 30, H264Profile: 100, H264Level: 32 });
    Check(output.Session.GetStatisticsSnapshot()?.Media?.Encoding?.EncoderVideoTargetBitrate is null);
    Check(output.SetTargetBitrate(500_000) == 500_000);
    Check(output.Session.GetStatisticsSnapshot()?.Media?.Encoding?.EncoderVideoTargetBitrate == 500_000);
    var estimate = typeof(MediaMixerOutput).GetMethod("ApplyReceiverEstimate",
        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
    void Feedback(int bitrate) => estimate.Invoke(output, [new ConnectionStatistics(default, default, TimeSpan.Zero)
        { ReceiverEstimatedBitrate = bitrate, ReceiverEstimateAge = TimeSpan.Zero }]);
    foreach (var rejection in new Exception[] { new InvalidOperationException(), new ArgumentOutOfRangeException(),
        new NotSupportedException(), new System.Runtime.InteropServices.COMException(), new IOException() })
    {
        videoFactory.Last.RejectTarget = rejection;
        Feedback(900);
        Check(output.Session.GetStatisticsSnapshot()?.Media?.Encoding?.EncoderVideoTargetBitrate == 500_000);
    }
    Expect<IOException>(() => output.SetTargetBitrate(900));
    videoFactory.Last.RejectTarget = null;
    Feedback(450_000);
    Check(output.Session.GetStatisticsSnapshot()?.Media?.Encoding?.EncoderVideoTargetBitrate == 450_000);
    output.RequestKeyFrame();
    mixer.MixVideo([], surface, TimeSpan.FromTicks(500));
    Check(session.Video.Single() is { IsKeyFrame: true, PresentationTime.Ticks: 500, DecodeTime.Ticks: 400 });
    MixAudio(480, 1, 0);
    Check(session.Audio.Count == 0);
    MixAudio(1440, 2, 10);
    Check(session.Audio.Count == 2);
    var stats = output.GetStatistics(resetInterval: true);
    Check(stats.Connection != null && stats.Capture.Count == 0 && stats.Encoding is
        { VideoGeneration: > 0, AudioGeneration: > 0, EncoderVideoTargetBitrate: 450_000,
          VideoBitrate: 1_800_000, AudioBitrate: 128_000, Interval.VideoUnits: 1, Interval.AudioUnits: 2 });
    Check(output.GetEncodingStatistics() is { Interval.VideoUnits: 0, Interval.AudioUnits: 0, Total.VideoUnits: 1 });
    using (var unrelated = new ManagedMediaMixer(160, 96))
        Expect<ArgumentException>(() => output.GetStatistics(unrelated));
    session.MissingSrtCounters = true;
    Check(output.Session.GetStatisticsSnapshot() == null);
    Check(output.Session.GetStatisticsSnapshot(resetInterval: true, includeUnavailableSrt: true) is
        { Connection: { IsSrt: true, Srt: null }, Media.Encoding: { EncoderVideoTargetBitrate: 450_000, Total.VideoUnits: 1 } });
    session.MissingSrtCounters = false;
    Check(audioFactory.Last.Blocks[0].Take(480).All(s => s == 1));
    Check(audioFactory.Last.Blocks[0].Skip(480).All(s => s == 2));
    MixAudio(800, 3, 140); // Explicit 100 ms discontinuity, then a partial tail.
}
Check(session.Closed && session.Disposed && videoFactory.Last.Disposed && audioFactory.Last.Disposed);
Check(session.Video.Count == 2 && session.Video[1].PresentationTime.Ticks == 1000);
Check(session.Audio.Select(s => s.PresentationTime.TotalMilliseconds).SequenceEqual([0d, 20d, 40d, 140d, 160d]));
Check(audioFactory.Last.Blocks[2].All(s => s == 0));
Check(audioFactory.Last.Blocks[3].Take(800).All(s => s == 3));
Check(audioFactory.Last.Blocks[3].Skip(800).All(s => s == 0));
Check(audioFactory.Last.Blocks[4].All(s => s == 0));
mixer.MixVideo([], surface, TimeSpan.Zero);
MixAudio(960, 4, 200);
Check(session.Audio.Count == 5 && session.Video.Count == 2);

session = new CaptureSession { Reject = true };
try { using var output = Start(); throw new Exception("Expected startup failure."); }
catch (IOException) { }
Check(session.Disposed && videoFactory.Last.Disposed && audioFactory.Last.Disposed);
// A backend with an invalid packet size may not be able to construct a stream format.
audioFactory.SamplesPerFrame = 1024;
Expect<NotSupportedException>(() => Start());
Check(!audioFactory.Last.FormatRead && audioFactory.Last.DisposeCount == 1 && videoFactory.Last.Disposed);
audioFactory.SamplesPerFrame = 960;
session = new CaptureSession { RejectVideo = true };
using (var output = Start())
{
    MixAudio(100, 1, 0);
    try { mixer.MixVideo([], surface, TimeSpan.Zero); throw new Exception("Expected write failure."); }
    catch (IOException) { }
}
Check(session.Closed && session.Disposed && session.Audio.Count == 0 && !videoFactory.Last.Drained);
session = new CaptureSession();
using (var cancel = new CancellationTokenSource())
{
    using var output = Start(cancel.Token);
    Task.Run(() =>
    {
        Expect<InvalidOperationException>(() => MixAudio(960, 1, 0));
        Expect<InvalidOperationException>(output.Dispose);
    }).GetAwaiter().GetResult();
    Check(!session.Closed && !session.Disposed && session.Audio.Count == 0);
    MixAudio(960, 1, 0);
    cancel.Cancel();
    Expect<OperationCanceledException>(() => mixer.MixVideo([], surface, TimeSpan.Zero));
}
Check(session.Closed && session.Disposed && !videoFactory.Last.Drained && session.Audio.Count == 1);
Check(session.CloseToken.CanBeCanceled && !session.CloseToken.IsCancellationRequested);
session = new CaptureSession();
Expect<OperationCanceledException>(() => Start(new CancellationToken(canceled: true)));
Check(session.Format is null);

Console.WriteLine("Mixer registration, controls, timing, padding, thread affinity, cancellation and cleanup passed.");

// A registry session must be returned directly to the mixer, with no wrapper or second transport.
var registry = new StreamSessionRegistry();
var registered = new CaptureSession();
int opens = 0;
registry.RegisterPublisher("fixture", endpoint =>
{
    Check(endpoint.Host == "host" && endpoint.AbsolutePath == "/live");
    opens++;
    return registered;
});
StreamSession? created = null;
var publication = MediaMixerOutput.StartPublishing(mixer,
    format => created = registry.CreatePublishingSession("fixture://host/live", format),
    videoRegistry: videoRegistry, audioRegistry: audioRegistry);
var active = publication.Session;
using (publication)
{
    Check(ReferenceEquals(active, created) && active.IsConnected && opens == 1);
    Check(registered.Format is { Video: { Width: 160, Height: 96 }, Audio.Channels: 1 } format &&
        format.Video.DecoderConfiguration.Span.SequenceEqual(new byte[] { 1 }) &&
        format.Audio.DecoderConfiguration.Span.SequenceEqual(new byte[] { 9 }));
    mixer.MixVideo([], surface, TimeSpan.FromTicks(500));
    MixAudio(960, 1, 0);
    Check(active.GetStatisticsSnapshot() is
        { Attempt: 1, Media.Encoding.Total: { VideoBytes: 2, AudioBytes: 1 } });
}
Check(registered.Closed && registered.Disposed && registered.Video.Count == 2 && registered.Audio.Count == 2);
Check(active.GetLifecycleHistory().Select(e => e.Kind).SequenceEqual([
    StreamSessionEventKind.ConnectionAttempt, StreamSessionEventKind.PublishStarted, StreamSessionEventKind.SessionClosed]));
Check(active.GetStatisticsSnapshot() == null);
Expect<ObjectDisposedException>(() => active.ConnectAsync().GetAwaiter().GetResult());
Console.WriteLine("Registered mixer publisher, format, traffic, lifecycle and disposal passed.");

// Close during encoding or a pending send. A later preview must still get that callback.
foreach (string phase in new[] { "video", "audio", "send" })
{
    session = new CaptureSession();
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    using var output = Start(timeout.Token);
    var later = new Preview();
    mixer.RegisterOutput(later);
    void Close() => output.Session.CloseAsync(timeout.Token).GetAwaiter().GetResult();
    if (phase == "audio")
    {
        audioFactory.Last.OnEncode = Close;
        MixAudio(960, 1, 0);
        Check(later.Audio == 1 && session.Audio.Count == 0);
    }
    else
    {
        if (phase == "video") videoFactory.Last.OnEncode = Close;
        else session.StopDuringSend = () => output.Session.CloseAsync(timeout.Token);
        mixer.MixVideo([], surface, TimeSpan.Zero);
        Check(later.Video == 1 && session.Video.Count == 0);
    }
    Close();
    Check(session.Disposed);
    mixer.UnregisterOutput(later);
}
Console.WriteLine("Stopping during video/audio encoding and pending send preserved preview.");

// A connection attempt owns neither the host mixer nor the other outputs.
var preview = new Preview();
mixer.RegisterOutput(preview);
mixer.StartRunning();
session = new CaptureSession();
var primary = session;
using (var first = Start())
{
    Check(first.Session.Mode == StreamSessionMode.Publish && first.Session.IsConnected);
    Expect<InvalidOperationException>(() => MediaMixerOutput.StartPublishing(mixer, _ => first.Session,
        videoRegistry: videoRegistry, audioRegistry: audioRegistry));
    Check(first.Session.IsConnected);
    session = new CaptureSession();
    using (var second = Start())
    {
        mixer.MixVideo([], surface, TimeSpan.Zero);
        MixAudio(960, 1, 0);
        Check(primary.Video.Count == 1 && session.Video.Count == 1 && session.Audio.Count == 1);
        Check(first.GetEncodingStatistics().VideoGeneration != second.GetEncodingStatistics().VideoGeneration);
        Check(first.GetEncodingStatistics().AudioGeneration != second.GetEncodingStatistics().AudioGeneration);
        second.Session.CloseAsync().GetAwaiter().GetResult();
        mixer.MixVideo([], surface, TimeSpan.FromMilliseconds(20));
        MixAudio(960, 2, 20);
        Check(session.Video.Count == 1 && session.Audio.Count == 1 && session.Disposed);
    }
    session = new CaptureSession { Reject = true };
    Expect<IOException>(() => Start());
    Check(session.Disposed && mixer.IsRunning && first.Session.IsConnected);
    session = new CaptureSession();
    using (var replacement = Start())
    {
        mixer.MixVideo([], surface, TimeSpan.FromMilliseconds(40));
        MixAudio(960, 3, 40);
        Check(session.Video.Count == 1 && session.Audio.Count == 1);
    }
    Check(primary.Video.Count == 3 && primary.Audio.Count == 3);
}
mixer.MixVideo([], surface, TimeSpan.FromMilliseconds(60));
MixAudio(960, 4, 60);
Check(primary.Disposed && mixer.IsRunning && preview.Video == 4 && preview.Audio == 4);
mixer.UnregisterOutput(preview);
mixer.StopRunning();
foreach (var url in new[] { "srt://localhost:9000", "srt://:9000?mode=listener", "srt://:0" })
    Expect<NotSupportedException>(() => MediaMixerOutput.StartPublishing(mixer, url,
        new MediaMixerEncoding { VideoCodec = VideoStreamCodec.Av1 }));
Expect<NotSupportedException>(() => MediaMixerOutput.StartPublishing(mixer, "https://example.invalid/whip",
    new MediaMixerEncoding { MaxBFrames = 2 }));
Expect<NotSupportedException>(() => MediaMixerOutput.StartPublishing(mixer, () => session,
    new MediaMixerEncoding { MaxBFrames = 2 }, videoRegistry: videoRegistry, audioRegistry: audioRegistry));
Expect<NotSupportedException>(() => MediaMixerOutput.StartPublishing(mixer, "https://example.invalid/whip",
    new MediaMixerEncoding(AudioCodec: AudioStreamCodec.AacRaw)));
Expect<ArgumentException>(() => MediaMixerOutput.StartPublishing(mixer, () => session,
    new MediaMixerEncoding { VideoCodec = VideoStreamCodec.Vp8, H264Level = 31 }));
foreach (var codec in new[] { VideoStreamCodec.HevcAnnexB, VideoStreamCodec.Av1, VideoStreamCodec.Vp8, VideoStreamCodec.Vp9 })
    Expect<ArgumentException>(() => MediaMixerOutput.StartPublishing(mixer, () => session,
        new MediaMixerEncoding { VideoCodec = codec, H264Profile = 66 }, new CancellationToken(canceled: true)));
Console.WriteLine("Independent publishing sessions, preview, restart and startup rollback passed.");

// A native file sink must never migrate to a session worker. Use a simulated
// sink to exercise the same internal entry point on hosts without Windows codecs.
var record = typeof(MediaMixerOutput).GetMethod("StartRecording",
    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
    .CreateDelegate<Func<MediaMixer, Func<IStreamSession>, MediaMixerEncoding, MediaRecordingTracks,
        CancellationToken, VideoCodecRegistry?, AudioCodecRegistry?, MediaMixerOutput>>();
foreach (var tracks in new[] { MediaRecordingTracks.Video, MediaRecordingTracks.Audio, MediaRecordingTracks.AudioVideo })
{
    bool video = tracks.HasFlag(MediaRecordingTracks.Video), audio = tracks.HasFlag(MediaRecordingTracks.Audio);
    var previousVideo = videoFactory.Last;
    var previousAudio = audioFactory.Last;
    var sink = new CaptureSession { Owner = Environment.CurrentManagedThreadId };
    var recording = record(mixer, () => sink, new(VideoBitrate: video ? 1_000_000 : 0,
        AudioBitrate: audio ? 128_000 : 0), tracks, default, videoRegistry, audioRegistry);
    using (recording)
    {
        Check(recording.GetVideoTrackDiagnostics(0).HasValue == video);
        mixer.MixVideo([], surface, TimeSpan.Zero);
        MixAudio(960, 1, 0);
        Check((videoFactory.Last != previousVideo) == video && (audioFactory.Last != previousAudio) == audio);
        Check(sink.Video.Count == (video ? 1 : 0) && sink.Audio.Count == (audio ? 1 : 0));
        var stats = recording.GetEncodingStatistics();
        Check(stats.VideoGeneration.HasValue == video && stats.AudioGeneration.HasValue == audio);
        Check((stats.VideoBitrate > 0) == video && (stats.AudioBitrate > 0) == audio);
    }
    var final = recording.GetEncodingStatistics();
    Check(sink.Closed && sink.Disposed && final.Total.VideoUnits == (video ? 2 : 0)
        && final.Total.AudioUnits == (audio ? 2 : 0));
}
// A cancelled recording worker must close the file without sending a partial tail.
// Normal disposal drains each enabled track, as tested above.
using (var stop = new CancellationTokenSource())
{
    var sink = new CaptureSession { Owner = Environment.CurrentManagedThreadId };
    using (var output = record(mixer, () => sink, new(), MediaRecordingTracks.AudioVideo,
        stop.Token, videoRegistry, audioRegistry))
    {
        mixer.MixVideo([], surface, TimeSpan.Zero);
        MixAudio(1024, 1, 0);
        Check(sink.Video.Count == 1 && sink.Audio.Count == 1);
        stop.Cancel();
        Expect<OperationCanceledException>(() => MixAudio(1024, 1, 22));
    }
    Check(sink.Closed && sink.Disposed && !videoFactory.Last.Drained && sink.Video.Count == 1 && sink.Audio.Count == 1);
    Check(sink.CloseToken.CanBeCanceled && !sink.CloseToken.IsCancellationRequested);
}
Console.WriteLine("AVC level, statistics, worker affinity, single-track drain and recording cancellation passed.");

foreach (var option in args)
{
    if (option == "--reorder")
    {
        foreach (var candidate in new[] { VideoStreamCodec.H264AnnexB, VideoStreamCodec.HevcAnnexB })
        {
            if (CodecCapabilities.GetBFrameEncoder(candidate) is not { } route) continue;
            var requested = new MediaMixerEncoding
            {
                VideoCodec = candidate, VideoEncoderIdentifier = route.FactoryIdentifier, MaxBFrames = 2,
                H264Level = candidate == VideoStreamCodec.H264AnnexB ? 32u : null, GopSize = 30
            };
            var source = new MediaMixer(640, 360, null, new MixerAudioFormat(48_000, 1));
            // Reject unbounded PTS lookahead before opening either network transport.
            if (OperatingSystem.IsMacOS())
            {
                foreach (var url in new[] { "rtmp://127.0.0.1:1/live/test", "srt://127.0.0.1:1" })
                {
                    try
                    {
                        using var unexpected = MediaMixerOutput.StartPublishing(source, () => StreamSessionFactory.CreatePublisher(url),
                            requested with { FrameRate = 1, MaxBFrames = 4 }, audioRegistry: audioRegistry);
                        throw new Exception("Accepted an excessive reorder window.");
                    }
                    catch (NotSupportedException error) when (error.Message.Contains("reorder window")) { }
                }
            }
            var pixels = new byte[source.VideoFrameBytes];
            var capturedVideo = new CaptureSession();
            const int count = 35;
            using (var output = MediaMixerOutput.StartPublishing(source, () => capturedVideo, requested, audioRegistry: audioRegistry))
            {
                Check(capturedVideo.Format?.Video.MaxBFrames == 2);
                var silence = new short[48_000 / requested.FrameRate];
                for (int i = 0; i < count; i++)
                {
                    pixels.AsSpan().Fill((byte)(40 + i));
                    var pts = TimeSpan.FromTicks(i * TimeSpan.TicksPerSecond / requested.FrameRate);
                    ((IMediaMixerOutput)output).OnVideo(pts, pixels, 640, 360);
                    source.MixAudio([], silence, pts);
                }
            }
            Check(capturedVideo.Video.Count == count && capturedVideo.Audio.Count > 0);
            Check(audioFactory.Last.Blocks.All(block => block.All(sample => sample == 0)));
            Check(capturedVideo.Video.Select(s => s.PresentationTime.Ticks).Order().SequenceEqual(
                Enumerable.Range(0, count).Select(i => i * TimeSpan.TicksPerSecond / 30)));
            var times = capturedVideo.Video.Select(s => s.DecodeTime).ToArray();
            Check(times.All(t => t == null) || times.Zip(times.Skip(1)).All(t => t.First < t.Second));
            Console.WriteLine($"PASS: {candidate} reordered mixer publication, timestamps and final drain.");
        }
        continue;
    }
    if (option == "--aac-settings")
    {
        var preset = KotlinCompatibilityProfile.AacEncoderSettings;
        foreach (int rate in new[] { 44_100, 48_000 })
        foreach (int channels in new[] { 1, 2 })
        {
            int bitrate = channels == 2 ? 128_000 : OperatingSystem.IsWindows() ? 96_000 : preset.Bitrate;
            var source = new MediaMixer(160, 96, null, new MixerAudioFormat(rate, channels));
            var log = new CaptureSession();
            using (var output = MediaMixerOutput.StartPublishing(source, () => log,
                new(AudioCodec: AudioStreamCodec.AacRaw, AudioBitrate: bitrate), videoRegistry: videoRegistry))
            {
                source.MixAudio([], new short[3 * 1024 * channels], TimeSpan.Zero);
            }
            Check(log.Format?.Audio is { Codec: AudioStreamCodec.AacRaw } format &&
                format.Channels == channels && format.SampleRate == rate && log.Format.AudioBitrate == bitrate);
            Check(log.Audio.Count >= 3 && log.Audio.All(packet => !packet.Data.IsEmpty));
            for (int i = 0; i < log.Audio.Count; i++)
                Check(log.Audio[i].PresentationTime.Ticks == i * 1024L * TimeSpan.TicksPerSecond / rate);
        }
        Console.WriteLine("Native mixer AAC 44.1/48 kHz mono and stereo passed.");
        continue;
    }
    if (option == "--av1")
    {
        CheckAv1Bitrates(hlg: false);
        CheckAv1Bitrates(hlg: true);
        continue;
    }
    if (option == "--vpx")
    {
        session = new CaptureSession();
        using var output = MediaMixerOutput.StartPublishing(mixer, () => session,
            new MediaMixerEncoding(FrameRate: 1)
            {
                VideoCodec = VideoStreamCodec.Vp8, VideoRenditions = [new(1, 400_000)],
                VideoInputs = [new(3, 80, 48, 200_000)]
            }, audioRegistry: audioRegistry);
        // VP8 caps the target at whole kbps of raw input (160 x 96 x 24 x 1).
        Check(output.Session.GetStatisticsSnapshot()?.Media?.Encoding is
            { VideoBitrate: 1_800_000, EncoderVideoTargetBitrate: 368_000 });
        Check(output.GetTrackStatistics() is [{ TargetBitrate: 368_000 },
            { TrackId: 1, TargetBitrate: 92_000 }, { TrackId: 3, TargetBitrate: 92_000 }, _]);
        Console.WriteLine("VP8 requested and effective initial bitrate passed for all video tracks.");
        continue;
    }
    if (option == "--timeout")
    {
        session = new CaptureSession { StallClose = true };
        var output = Start();
        Expect<OperationCanceledException>(output.Dispose);
        Check(session.CloseToken.IsCancellationRequested && session.Disposed);
        Check(audioFactory.Last.Disposed && videoFactory.Last.Disposed);
        Console.WriteLine("Transport close timeout and disposal passed.");
        continue;
    }
    var codec = option switch
    {
        "--opus" => AudioStreamCodec.Opus,
        "--aac" => AudioStreamCodec.AacRaw,
        _ => throw new ArgumentException("Expected --opus, --aac, --aac-settings, --av1, --vpx, --reorder or --timeout.")
    };
    var captured = new CaptureSession();
    using (var output = MediaMixerOutput.StartPublishing(mixer, () => captured, new(AudioCodec: codec)))
    {
        for (int n = 0; n < 10; n++)
        {
            mixer.MixVideo([], surface, TimeSpan.FromSeconds(n / 30d));
            MixAudio(960, 1200, 20 * n);
        }
    }
    Check(captured.Format?.Audio.Codec == codec && captured.Audio.Count > 9 && captured.Video.Count > 0);
    Check(captured.Audio.All(packet => !packet.Data.IsEmpty));
    if (codec == AudioStreamCodec.AacRaw)
    {
        using var encoder = AudioCodec.CreateEncoder(codec, new(48_000, 1, 128_000));
        var delay = TimeSpan.FromTicks((long)encoder.Lookahead * TimeSpan.TicksPerSecond / 48_000);
        Check(delay > TimeSpan.Zero && captured.Video[0].PresentationTime == captured.Audio[0].PresentationTime + delay);
        Check(captured.Video[0].DecodeTime is not { } dts || dts == delay);

        var gap = new CaptureSession();
        using (var output = MediaMixerOutput.StartPublishing(mixer, () => gap, new(AudioCodec: codec)))
        {
            short[] pulse = new short[3072];
            for (int i = 2400; i < pulse.Length; i++)
                pulse[i] = (short)(10000 * Math.Sin(i * Math.PI / 24));
            mixer.MixAudio([new AudioTrack(pulse, 1)], new short[pulse.Length], TimeSpan.Zero);
            MixAudio(1024, 0, 164); // 64 ms of input followed by a 100 ms gap.
        }
        using var decoder = AudioCodec.CreateAacDecoder(encoder.GetStreamFormat().DecoderConfiguration.Span);
        double peak = 0, at = 0;
        foreach (var packet in gap.Audio)
        {
            var decoded = decoder.Decode(packet.Data.Span, out _, out _) ?? [];
            for (int i = 0; i < decoded.Length; i += 2)
            {
                if (Math.Abs((int)decoded[i]) <= peak) continue;
                peak = Math.Abs((int)decoded[i]);
                at = packet.PresentationTime.TotalMilliseconds + i / 96d;
            }
        }
        Console.WriteLine($"Decoded pre-gap AAC pulse peak {peak} at {at:F2} ms.");
        Check(peak > 1000 && at - delay.TotalMilliseconds is >= 49 and <= 65);
    }
    Check(captured.Video.Any(packet => packet.IsKeyFrame && !packet.Data.IsEmpty));
    Console.WriteLine($"Native mixer output H.264 + {codec}: {captured.Video.Count} video / {captured.Audio.Count} audio.");
}

void CheckAv1Bitrates(bool hlg)
{
    var source = new MediaMixer(320, 192, null, new MixerAudioFormat(48_000, 1));
    using var scene = hlg ? new HlgVideoOutput(source.Width, source.Height, VideoCompositorMode.Cpu) : null;
    var settings = new MediaMixerEncoding(VideoBitrate: 350_999)
    {
        VideoCodec = VideoStreamCodec.Av1, PreferHardware = false,
        VideoRenditions = hlg ? [] : [new(1, 180_500)],
        VideoInputs = hlg ? [] : [new(3, 160, 96, 120_001)]
    };
    var sink = new CaptureSession();
    using var output = MediaMixerOutput.StartPublishing(source, () => sink, settings,
        videoRegistry: scene?.Registry, audioRegistry: audioRegistry);

    void CheckTargets(int primary, int rendition = 180_000, int input = 120_000)
    {
        Check(output.GetEncodingStatistics() is { VideoBitrate: 350_999 } mixerStats &&
            mixerStats.EncoderVideoTargetBitrate == primary);
        Check(output.Session.GetStatisticsSnapshot()?.Media?.Encoding is { VideoBitrate: 350_999 } sessionStats &&
            sessionStats.EncoderVideoTargetBitrate == primary);
        var tracks = output.GetTrackStatistics();
        Check(tracks[0] is { IsVideo: true, TrackId: 0 } && tracks[0].TargetBitrate == primary);
        if (!hlg)
            Check(tracks is [_, { TrackId: 1 }, { TrackId: 3 }, _] &&
                tracks[1].TargetBitrate == rendition && tracks[2].TargetBitrate == input);
    }

    void RejectSubKilobit(byte id)
    {
        if (hlg || OperatingSystem.IsWindows())
            Expect<NotSupportedException>(() => output.SetTargetBitrate(id, 999));
        else
            Expect<ArgumentOutOfRangeException>(() => output.SetTargetBitrate(id, 999));
    }

    CheckTargets(350_000);
    Check(output.SetTargetBitrate(350_999) == 350_000);
    CheckTargets(350_000);
    Check(output.SetTargetBitrate(310_892) == 310_000);
    RejectSubKilobit(0);
    CheckTargets(310_000);
    if (!hlg)
    {
        Check(output.SetTargetBitrate(1, 185_007) == 185_000);
        Check(output.SetTargetBitrate(3, 95_999) == 95_000);
        RejectSubKilobit(3);
        CheckTargets(310_000, 185_000, 95_000);
        Check(sink.Format?.AdditionalVideoTracks is [{ Bitrate: 180_500 }, { Bitrate: 120_001 }]);
        output.OnVideoTrack(3, default, new byte[160 * 96 * 3 / 2], 160, 96);
    }
    ((IMediaMixerOutput)output).OnVideo(default, scene?.Compose([]) ?? new byte[source.VideoFrameBytes],
        source.Width, source.Height);
    Check(sink.Video.Count == (hlg ? 1 : 3) && sink.Video.All(packet => !packet.Data.IsEmpty));
    Console.WriteLine($"AV1 {(hlg ? "HLG" : "SDR")} requested and applied bitrates, repeated and rejected updates passed.");
}

static void Expect<T>(Action action) where T : Exception
{
    try { action(); }
    catch (T) { return; }
    throw new InvalidOperationException($"Expected {typeof(T).Name}.");
}

static void Check(bool ok, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
{
    if (!ok) throw new InvalidOperationException($"Mixer validation failed at line {line}.");
}

sealed class Preview : IFormattedMediaMixerOutput
{
    public int Video, Audio;
    public void OnVideo(TimeSpan at, ReadOnlySpan<byte> frame, int width, int height) => Video++;
    public void OnAudio(TimeSpan at, ReadOnlySpan<short> samples, MixerAudioFormat format) => Audio++;
}

sealed class CaptureSession : IStreamSession, IConnectionStatisticsSource
{
    public int? Owner;
    private void CheckOwner()
    {
        if (Owner.HasValue && Owner != Environment.CurrentManagedThreadId)
            throw new InvalidOperationException("Native recording left its owner thread.");
    }
    public bool MissingSrtCounters;
    public ConnectionStatistics GetStatistics(bool resetInterval = false) =>
        new(default, default, TimeSpan.FromSeconds(1)) { IsSrt = MissingSrtCounters };
    public Func<Task>? StopDuringSend;
    public bool Reject, RejectVideo, Closed, Disposed, StallClose;
    public CancellationToken CloseToken;
    public StreamPublishFormat? Format;
    public readonly List<StreamSample> Video = [], Audio = [];
    public Task Completion { get; } = Task.Delay(Timeout.Infinite);
    public Task PublishAsync(StreamPublishFormat format, CancellationToken cancellation)
    {
        CheckOwner();
        if (Reject) throw new IOException();
        Format = format;
        return Task.CompletedTask;
    }
    public Task<bool> SendVideoAsync(StreamSample sample, CancellationToken cancellation)
    {
        CheckOwner();
        if (RejectVideo) throw new IOException();
        if (StopDuringSend is not null)
        {
            _ = StopDuringSend();
            cancellation.WaitHandle.WaitOne(TimeSpan.FromSeconds(5));
            cancellation.ThrowIfCancellationRequested();
        }
        Video.Add(sample);
        return Task.FromResult(true);
    }
    public Task SendAudioAsync(StreamSample sample, CancellationToken cancellation)
    {
        CheckOwner();
        Audio.Add(sample);
        return Task.CompletedTask;
    }
    public Task CloseAsync(CancellationToken cancellation)
    {
        CheckOwner();
        Closed = true;
        CloseToken = cancellation;
        return StallClose ? Task.Delay(Timeout.Infinite, cancellation) : Task.CompletedTask;
    }
    public void Dispose() { CheckOwner(); Disposed = true; }
}

sealed class TestVideoFactory(bool packedOnly = false, int? packedWidth = null) : IVideoEncoderFactory
{
    public TestVideo Last = null!;
    public readonly List<TestVideo> Created = [];
    public VideoEncoderSettings? Settings;
    public string Identifier => "test";
    public IReadOnlyCollection<VideoStreamCodec> Codecs => [VideoStreamCodec.H264AnnexB];
    public bool IsAvailable(VideoStreamCodec codec, VideoEncoderSettings settings) => true;
    public IVideoEncoder Create(VideoStreamCodec codec, VideoEncoderSettings settings)
    {
        Settings = settings;
        if (packedOnly || settings.Width == packedWidth) return new PackedVideo();
        Created.Add(Last = new());
        return Last;
    }
}

sealed class TestVideo : PackedVideo, IGpuVideoEncoder
{
    public bool AcceptGpu;
    public int GpuFrames, Checks;
    public bool CanEncode(GpuVideoFrame frame) { Checks++; return AcceptGpu; }
    public IReadOnlyList<EncodedSample> EncodeGpu(GpuVideoFrame frame, long time, long duration)
    {
        if (!AcceptGpu) throw new InvalidOperationException("Unexpected GPU input.");
        GpuFrames++;
        if (SuppressPackets) return [];
        return [new EncodedSample([1, 2], time)];
    }
}

class PackedVideo : IVideoEncoder
{
    public bool Disposed, Drained, KeyFrame;
    public bool CapturePixels, SuppressPackets;
    public byte[]? Pixels;
    public bool FailDispose, RejectKeyFrame, FailKeyFrame;
    public void Dispose()
    {
        Disposed = true;
        if (FailDispose) throw new IOException("Test encoder cleanup failure.");
    }
    public byte[] ReadSequenceHeader() => [1];
    public Exception? RejectTarget;
    public int SetTargetBitrate(int bitrate) => RejectTarget is { } error ? throw error : bitrate;
    public void RequestKeyFrame()
    {
        if (FailKeyFrame) throw new IOException();
        if (RejectKeyFrame) throw new NotSupportedException();
        KeyFrame = true;
    }
    public Action? OnEncode;
    public IReadOnlyList<EncodedSample> Encode(ReadOnlySpan<byte> nv12, long time, long duration)
    {
        OnEncode?.Invoke();
        if (SuppressPackets) return [];
        if (CapturePixels) Pixels = nv12.ToArray();
        return [new EncodedSample([1, 2], time) { IsKeyFrame = KeyFrame, DecodeTimestamp = time - 100 }];
    }
    public IReadOnlyList<EncodedSample> Drain()
    {
        Drained = true;
        return [new EncodedSample([3], 1000)];
    }
}

sealed class TestAudioFactory : IAudioEncoderFactory
{
    public TestAudio Last = null!;
    public int SamplesPerFrame = 960;
    public string Identifier => "test";
    public IReadOnlyCollection<AudioStreamCodec> Codecs => [AudioStreamCodec.Opus];
    public bool IsAvailable(AudioStreamCodec codec, AudioEncoderSettings settings) => true;
    public IAudioEncoder Create(AudioStreamCodec codec, AudioEncoderSettings settings) => Last = new(SamplesPerFrame, settings.Channels);
}

sealed class TestAudio(int samplesPerFrame, int channels) : IAudioEncoder
{
    public int DisposeCount;
    public bool Disposed => DisposeCount != 0;
    public bool FormatRead;
    public Action? OnEncode;
    public readonly List<short[]> Blocks = [];
    public void Dispose() => DisposeCount++;
    public bool TimingUnavailable;
    public int SamplesPerFrame => TimingUnavailable ? throw new ObjectDisposedException("encoder") : samplesPerFrame;
    public int Lookahead => TimingUnavailable ? throw new ObjectDisposedException("encoder") : 312;
    public AudioStreamFormat GetStreamFormat()
    {
        FormatRead = true;
        return new(AudioStreamCodec.Opus, 48_000, channels, new byte[] { 9 });
    }
    public byte[] Encode(ReadOnlySpan<short> pcm)
    {
        OnEncode?.Invoke();
        Blocks.Add(pcm.ToArray());
        return [9];
    }
}
