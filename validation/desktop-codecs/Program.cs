using HaishinKit.Codecs;
using HaishinKit.Mixer;
using HaishinKit.Streaming;
using RtmpMonitor;

if (args is ["--decoder-drain"])
{
    HardwareDecoderDrainCheck.Run();
    return;
}

if (args is ["--hardware-drain"])
{
    HardwareDrainCheck.Run();
    return;
}

if (args is ["--hardware-timing"])
{
    HardwareTimingCheck.Run();
    return;
}

if (args is ["--av1-timing"])
{
    SoftwareTimingCheck.RunAv1();
    return;
}

if (args is ["--av1-sdr"] or ["--av1-sdr", "--compare-hkaom"])
{
    Av1SdrCheck.Run(args.Length == 2);
    return;
}

if (args is ["--vpx-timing"])
{
    SoftwareTimingCheck.RunVpx();
    return;
}

var settings = new VideoEncoderSettings(1280, 720, 30, 1_800_000) { MaxBFrames = 2 };
static void Reject<T>(VideoEncoderSettings settings, string? factory = "media-foundation",
    VideoStreamCodec codec = VideoStreamCodec.H264AnnexB) where T : Exception
{
    try { using var encoder = VideoCodec.CreateEncoder(codec, settings, factoryIdentifier: factory); }
    catch (T) { return; }
    throw new Exception("Unexpectedly accepted B-frame settings.");
}
Reject<ArgumentOutOfRangeException>(settings with { MaxBFrames = -1 });
Reject<ArgumentOutOfRangeException>(settings with { MaxBFrames = 17 });
Reject<NotSupportedException>(settings, null);
Reject<NotSupportedException>(settings, "libvpx", VideoStreamCodec.Vp8);
Reject<NotSupportedException>(settings, codec: VideoStreamCodec.Av1);
Reject<NotSupportedException>(settings with { H264Profile = 66 });
if (!OperatingSystem.IsWindows())
    Reject<NotSupportedException>(settings);
#if WINDOWS
var sdk = typeof(VideoCodec).Assembly;
if (sdk.GetExportedTypes().Any(t => t.Name is "MfCodec" or "MediaFoundationVideoCodec" or "MediaFoundationAudioCodec") ||
    typeof(HaishinKit.Codecs.MediaFoundation.MediaFoundationDxgiVideoCodec).GetMethod("CreateNvenc") != null)
    throw new Exception("A retired Media Foundation implementation is still public.");
#endif
Reject<NotSupportedException>(settings, "openh264");
Reject<NotSupportedException>(settings, "linux-software");
Reject<NotSupportedException>(settings with { H264Profile = 66 }, "video-toolbox");
foreach (var (backend, codec) in CodecCapabilities.HardwareEncoders)
{
    if (backend is not ("nvenc" or "vaapi")) continue;
    if (codec == VideoStreamCodec.Av1)
    {
        if (CodecCapabilities.GetBFrameEncoder(codec, backend) != null)
            throw new InvalidDataException("AV1 cannot use B-frame overrides.");
        continue;
    }
    var route = CodecCapabilities.GetBFrameEncoder(codec, backend);
    string expected = OperatingSystem.IsWindows() ? "media-foundation-nvenc" : backend;
    if (route?.FactoryIdentifier != expected || route?.MaxBFrames != (backend == "nvenc" ? 4 : 16))
        throw new InvalidDataException($"Unexpected {backend} B-frame route for {codec}.");
    var invalid = settings with { MaxBFrames = route.Value.MaxBFrames + 1 };
    if (route.Value.MaxBFrames == 16) Reject<ArgumentOutOfRangeException>(invalid, expected, codec);
    else Reject<NotSupportedException>(invalid, expected, codec);
}
Console.WriteLine("PASS: shared encoder API and explicit B-frame selection guards.");

if (args.Contains("--software-drain")) SoftwareDrainCheck.Run();

// Direct Vulkan registration must trigger the WHIP probe even on a target with
// no Vulkan entry in HardwareEncoders. This check does not open a GPU session.
{
    var registry = new VideoCodecRegistry();
    var direct = new HaishinKit.Codecs.VulkanVideo.VulkanVideoEncoderFactory();
    registry.RegisterEncoder(direct);
    var hardware = typeof(VideoCodecRegistry).GetMethod("IsHardwareEncoder",
        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
    if (hardware.Invoke(registry, [direct.Identifier]) is not true || hardware.Invoke(registry, ["missing"]) is not false)
        throw new Exception("WHIP failed to recognize a directly registered Vulkan encoder.");
    Console.WriteLine("PASS: WHIP recognizes direct Vulkan registration independently of the target provider list.");
}

// Exercise the public factory independently of the target-specific provider list.
if ((OperatingSystem.IsWindows() || OperatingSystem.IsLinux()) &&
    !HaishinKit.Codecs.VulkanVideo.VulkanVideoEncoder.IsAvailable())
{
    var factory = new HaishinKit.Codecs.VulkanVideo.VulkanVideoEncoderFactory();
    foreach (var codec in factory.Codecs)
    foreach (int? profile in new int?[] { null, 77, 100 })
    {
        bool supported = profile == null || codec == VideoStreamCodec.H264AnnexB && profile == 100;
        try
        {
            using var encoder = factory.Create(codec, settings with { MaxBFrames = 0, H264Profile = profile });
            throw new Exception("Unexpected Vulkan Video encoder without a native bridge.");
        }
        catch (NotSupportedException error) when ((error.GetBaseException() is DllNotFoundException) == supported) { }
    }
    Console.WriteLine("PASS: direct Vulkan Video settings validation without a native bridge.");
}

if (args.Contains("--require-b-frames"))
{
    if (!OperatingSystem.IsMacOS())
        throw new PlatformNotSupportedException("Use the Linux VA-API or NVENC checks, or --require-mf-b-frames on Windows.");
    foreach (var codec in new[] { VideoStreamCodec.H264AnnexB, VideoStreamCodec.HevcAnnexB })
    {
        var route = CodecCapabilities.GetBFrameEncoder(codec) ?? throw new Exception($"Missing B-frame route for {codec}.");
        foreach (int limit in new[] { 1, 2, route.MaxBFrames })
        {
            var config = new VideoEncoderSettings(640, 360, 30, 850000) {
                MaxBFrames = limit, H264Level = codec == VideoStreamCodec.H264AnnexB ? 32u : null
            };
            using var encoder = VideoCodec.CreateEncoder(codec, config, factoryIdentifier: route.FactoryIdentifier);
            if (codec == VideoStreamCodec.H264AnnexB)
            {
                var header = encoder.ReadSequenceHeader();
                if (header is not { Length: > 7 } || (header[4] & 31) != 7 || header[5] != 77 || header[7] != 32)
                    throw new Exception("Missing explicit H.264 Main level 3.2.");
            }
            const long start = 1234567, duration = 333333;
            const int count = 53;
            var samples = new List<EncodedSample>();
            var pixels = new byte[640 * 360 * 3 / 2];
            pixels.AsSpan(640 * 360).Fill(128);
            for (int i = 0; i < count; i++)
            {
                if (i == 21) encoder.RequestKeyFrame();
                if (i == 35 && encoder.SetTargetBitrate(700000) != 700000) throw new Exception("Bitrate change failed.");
                pixels.AsSpan(0, 640 * 360).Fill(32);
                pixels.AsSpan((i * 5) * 640, 40 * 640).Fill(210);
                samples.AddRange(encoder.Encode(pixels, start + i * duration, duration));
            }
            samples.AddRange(encoder.Drain());
            CheckDrained(encoder, pixels, start + count * duration, duration);
            var pts = samples.Select(s => s.Timestamp).ToArray();
            if (samples.Count != count || !pts.Order().SequenceEqual(Enumerable.Range(0, count).Select(i => start + i * duration)) ||
                pts.SequenceEqual(pts.Order()) || samples.Any(s => s.Data.Length == 0 || !s.DecodeTimestamp.HasValue) ||
                !samples.Any(s => s.Timestamp == start + 21 * duration && s.IsKeyFrame == true))
                throw new Exception($"Unexpected {codec} output with B-frame limit {limit}.");
            for (int i = 1; i < count; i++)
                if (samples[i].DecodeTimestamp <= samples[i - 1].DecodeTimestamp || pts[i] > start + (i + limit) * duration)
                    throw new Exception($"Invalid {codec} timestamps at {limit} B-frames, index {i}.");
            Console.WriteLine($"PASS: {route.FactoryIdentifier} {codec}, {limit} B-frame limit, PTS/DTS, bitrate, keyframe and drain.");
        }
    }
}

foreach (var codec in new[] { VideoStreamCodec.H264AnnexB, VideoStreamCodec.HevcAnnexB })
{
    bool avc = codec == VideoStreamCodec.H264AnnexB;
    if (!args.Contains(avc ? "--require-mf-b-frames" : "--require-mf-hevc-b-frames")) continue;
#if WINDOWS
    if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Run this check on Windows.");
    using var encoder = VideoCodec.CreateEncoder(codec, settings with { H264Level = avc ? 32u : null },
        factoryIdentifier: "media-foundation");
    const long start = 5 * TimeSpan.TicksPerSecond;
    const int count = 60;
    long duration = TimeSpan.TicksPerSecond / settings.FrameRate;
    var frame = new byte[settings.Width * settings.Height * 3 / 2];
    frame.AsSpan(settings.Width * settings.Height).Fill(128);
    var packets = new List<EncodedSample>();
    for (int i = 0; i < count; i++)
    {
        // A moving band keeps inter-picture prediction useful across the sequence.
        var luma = frame.AsSpan(0, settings.Width * settings.Height);
        luma.Fill(32);
        luma.Slice(i * 8 * settings.Width, 48 * settings.Width).Fill(210);
        packets.AddRange(encoder.Encode(frame, start + i * duration, duration));
    }
    packets.AddRange(encoder.Drain());
    CheckDrained(encoder, frame, start + count * duration, duration);
    if (packets.Count != count || packets[0].Timestamp != start || packets.Any(p => p.Data.Length == 0))
        throw new Exception("Media Foundation lost frames or shifted the first PTS.");
    var pts = packets.Select(p => p.Timestamp).ToArray();
    if (pts.SequenceEqual(pts.Order()) || !pts.Order().SequenceEqual(Enumerable.Range(0, count).Select(i => start + i * duration)))
        throw new Exception($"Expected reordered {codec} frames with the original presentation timeline.");
    if (avc && !HasMainSps(encoder.ReadSequenceHeader() ?? []) && !packets.Any(p => HasMainSps(p.Data)))
        throw new Exception("Expected an H.264 Main level 3.2 SPS.");
    Console.WriteLine($"PASS: Media Foundation {codec}, reordered frames and input timestamps through drain.");

    static bool HasMainSps(ReadOnlySpan<byte> data)
    {
        // Annex B SPS, profile_idc, constraint flags and level_idc.
        for (int i = 0; i + 6 < data.Length; i++)
            if (data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 1 &&
                (data[i + 3] & 31) == 7 && data[i + 4] == 77 && data[i + 6] == 32) return true;
        return false;
    }
#else
    throw new PlatformNotSupportedException("Use the net10.0-windows target.");
#endif
}

static void CheckDrained(IVideoEncoder encoder, byte[] pixels, long time, long duration)
{
    if (encoder.Drain().Count != 0) throw new IOException("Repeated drain duplicated output.");
    try { encoder.Encode(pixels, time, duration); }
    catch (InvalidOperationException) { return; }
    throw new IOException("Encoder accepted another picture after drain.");
}

void CheckStartup(string[] args, bool local, bool smoke)
{
    if (SampleArguments.LocalMonitor(args) != local || SampleArguments.Smoke(args) != smoke)
        throw new Exception("Incorrect startup mode for " + string.Join(' ', args));
}
CheckStartup([], false, false);
CheckStartup(["--monitor"], true, false);
CheckStartup(["--smoke"], true, true);
CheckStartup(["--studio-smoke", "--smoke"], true, true);
CheckStartup(["--studio-smoke", "--monitor"], false, false);
CheckStartup(["--vp9", "--opus"], false, false);
foreach (var mode in new[] { "--interop-publish", "--interop-receive", "--studio-smoke" })
{
    string[] flags = [mode, "--monitor", "--nvdec", "--vp8", "--opus"];
    if (mode != "--studio-smoke") flags = [.. flags, "--smoke"];
    CheckStartup(flags, false, false);
    var untouched = new OutputViewModel(() => null, _ => false, _ => { }, _ => { }) { CodecIndex = 1, AudioCodecIndex = 1 };
    SampleArguments.ApplyCodecs(flags, untouched);
    if (untouched.CodecIndex != 1 || untouched.AudioCodecIndex != 1 || SampleArguments.Nvdec(flags))
        throw new Exception(mode + " must control its own codecs.");
}
if (SampleArguments.Nvdec([])) throw new Exception("NVDEC enabled by default.");
#if WINDOWS
bool supportsNvdec = OperatingSystem.IsWindows();
#else
bool supportsNvdec = OperatingSystem.IsLinux();
#endif
try
{
    if (!SampleArguments.Nvdec(["--smoke", "--nvdec"]) || !supportsNvdec)
        throw new Exception("Incorrect platform handling for --nvdec.");
}
catch (NotSupportedException) when (!supportsNvdec) { }

int previews = 0;
var row = new OutputViewModel(() => { previews++; return null; }, _ => false, _ => { }, _ => { });
if (!row.Codecs.SequenceEqual(new[] { "H.264", "HEVC", "AV1", "VP8", "VP9" }) ||
    !row.AudioCodecs.SequenceEqual(new[] { "Opus", "AAC-LC" }) || !row.ChooseAudio ||
    row.AudioCodecIndex != (OperatingSystem.IsLinux() ? 0 : 1))
    throw new Exception("Unexpected desktop codec choices or default.");
void Check(string url, int video, int audio, bool allowed)
{
    row.Url = url; row.AudioCodecIndex = audio; row.CodecIndex = video;
    if (row.AudioCodecIndex != audio) throw new Exception("Video selection silently changed audio codec.");
    int before = previews;
    row.ToggleCommand.Execute(null);
    if ((previews > before) != allowed) throw new Exception($"Unexpected protocol validation: {url}, {video}/{audio}: {row.Status}");
}
for (int video = 0; video < 5; video++)
for (int audio = 0; audio < 2; audio++)
{
    Check("rtmp://127.0.0.1:1935/live/test", video, audio, true);
    Check("http://127.0.0.1:8889/live/test/whip", video, audio, video == 0 && audio == 0);
    Check("srt://127.0.0.1:9000", video, audio, video < 2);
    Check("srt://:9000?mode=listener", video, audio, video < 2);
}
foreach (var (video, audio) in new[] { (-1, 0), (0, -1), (5, 1), (0, 2) })
    Check("rtmp://127.0.0.1:1935/live/test", video, audio, false);

// Follow the same CLI -> first output -> publisher path as the application.
async Task CheckCodecs(string[] args, VideoStreamCodec video, AudioStreamCodec audio)
{
    var program = new ProgramMixer();
    program.Ready.SetResult();
    var output = new OutputViewModel(() => program, _ => false, _ => { }, _ => { })
        { Url = "rtmp://127.0.0.1:1935/live/test" };
    SampleArguments.ApplyCodecs(args, output);
    if (program.Request != null || output.Active) throw new Exception("Startup options started publishing.");
    output.ToggleCommand.Execute(null);
    try
    {
        if (program.Request is not { } request || request.Video != video || request.Audio != audio)
            throw new Exception("Publisher ignored codec flags: " + string.Join(' ', args));
    }
    finally { await output.StopAsync(); }
}
await CheckCodecs([], VideoStreamCodec.H264AnnexB, OperatingSystem.IsLinux() ? AudioStreamCodec.Opus : AudioStreamCodec.AacRaw);
await CheckCodecs(["--monitor", "--aac", "--opus", "--av1", "--hevc", "--vp9", "--vp8"], VideoStreamCodec.Vp8, AudioStreamCodec.Opus);
await CheckCodecs(["--av1", "--hevc", "--vp9", "--aac"], VideoStreamCodec.Vp9, AudioStreamCodec.AacRaw);
await CheckCodecs(["--av1", "--hevc", "--aac"], VideoStreamCodec.HevcAnnexB, AudioStreamCodec.AacRaw);
foreach (var (flag, codec) in new[] { ("", VideoStreamCodec.H264AnnexB), ("--hevc", VideoStreamCodec.HevcAnnexB),
    ("--av1", VideoStreamCodec.Av1), ("--vp8", VideoStreamCodec.Vp8), ("--vp9", VideoStreamCodec.Vp9) })
{
    string[] flags = flag.Length == 0 ? [] : [flag];
    await CheckCodecs([.. flags, "--aac"], codec, AudioStreamCodec.AacRaw);
    await CheckCodecs(["--smoke", .. flags, "--opus"], codec, AudioStreamCodec.Opus);
}

// Hostless SRT listener URLs reach the first progress notification after connection.
foreach (var url in new[] { "srt://:9000?mode=listener", "srt://:0" })
{
    var program = new ProgramMixer();
    program.Ready.SetResult();
    var started = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    var listener = new OutputViewModel(() => program, _ => false,
        message => started.TrySetResult(message), _ => { }) { Url = url };
    var bound = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    listener.PropertyChanged += (_, e) =>
    {
        if (e.PropertyName == "Status" && listener.Status.Contains("42123")) bound.TrySetResult();
    };
    listener.ToggleCommand.Execute(null);
    try
    {
        await bound.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (listener.IsLive) throw new Exception("Listener reported live before accepting a peer.");
        program.Peer.SetResult();
        var message = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (!listener.IsLive || !message.Contains("SRT"))
            throw new Exception("SRT listener progress did not report the validated protocol.");
    }
    finally { await listener.StopAsync(); }
}

// The mixer validates the transport and codecs before observing cancellation.
// A cancelled token lets us exercise the public API without opening an encoder or socket.
var mixer = new MediaMixer(160, 96);
var cancelled = new CancellationToken(canceled: true);
void CheckDestination(string url, MediaMixerEncoding encoding, bool supported)
{
    try
    {
        using var output = MediaMixerOutput.StartPublishing(mixer, url, encoding, cancelled);
        throw new Exception("Cancelled publication started.");
    }
    catch (OperationCanceledException error) when (supported && error.CancellationToken == cancelled) { }
    catch (NotSupportedException) when (!supported) { }
}
foreach (var codec in new[] { VideoStreamCodec.H264AnnexB, VideoStreamCodec.HevcAnnexB, VideoStreamCodec.Av1, VideoStreamCodec.Vp8, VideoStreamCodec.Vp9 })
foreach (var audio in new[] { AudioStreamCodec.AacRaw, AudioStreamCodec.Opus })
{
    var encoding = new MediaMixerEncoding(AudioCodec: audio) { VideoCodec = codec };
    CheckDestination("rtmp://127.0.0.1:1935/live/test", encoding, true);
    CheckDestination("srt://127.0.0.1:9000", encoding,
        codec is VideoStreamCodec.H264AnnexB or VideoStreamCodec.HevcAnnexB);
    CheckDestination("https://127.0.0.1/live/test/whip", encoding,
        audio == AudioStreamCodec.Opus && codec is VideoStreamCodec.H264AnnexB or VideoStreamCodec.Vp8 or VideoStreamCodec.Vp9);
}
Console.WriteLine("PASS desktop startup flags, codec choices, preserved audio selection and RTMP/SRT/WHIP constraints in the sample and SDK; no connection/device opened");
