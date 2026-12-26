using System.Diagnostics;
using System.Net;
using HaishinKit.Streaming;
using HaishinKit.Streaming.Srt;
using HaishinKit.Containers.MpegTs;

var avc = new VideoStreamFormat(VideoStreamCodec.H264AnnexB, 160, 96, 30, default);
var aac = new AudioStreamFormat(AudioStreamCodec.AacRaw, 48000, 2, new byte[] { 0x11, 0x90 });
var opus = new AudioStreamFormat(AudioStreamCodec.Opus, 48000, 2,
    (byte[])[.. "OpusHead"u8, 1, 2, 56, 1, 0x80, 0xbb, 0, 0, 0, 0, 0]);
var format = new StreamPublishFormat(avc with { Codec = VideoStreamCodec.HevcAnnexB }, opus)
{
    AdditionalVideoTracks = [new(255, avc with { DecoderConfiguration = (byte[])[0, 0, 1, 0x67, 55] })],
    // Force a multi-packet PMT with a nonzero high length byte.
    AdditionalAudioTracks = [new(7, opus), .. Enumerable.Range(10, 15).Select(i =>
        new AudioTrackFormat((byte)i, aac, Language: "jpn")), new(255, aac, Language: "eng")]
};

string path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.ts");
try
{
    foreach (var invalid in new[]
    {
        format with { AdditionalVideoTracks = [new(1, avc with { MaxBFrames = 1 })] },
        format with { AdditionalVideoTracks = [new(1, avc with { Codec = VideoStreamCodec.Av1 })] },
        format with { AdditionalAudioTracks = [new(1, aac with { DecoderConfiguration = default })] },
        format with { AdditionalAudioTracks = Enumerable.Range(1, 100).Select(i => new AudioTrackFormat((byte)i, aac)).ToArray() }
    })
    {
        using var rejected = new TransportStreamRecording(path);
        try { await rejected.PublishAsync(invalid, default); throw new Exception("Accepted invalid TS format."); }
        catch (NotSupportedException) { }
        Require(!File.Exists(path), "Failed setup created a recording.");
    }

    using var output = new TransportStreamRecording(path);
    await output.PublishAsync(format, default);
    try { await output.SendVideoAsync(new(default, default) { TrackId = 7 }, default); throw new Exception("Unknown video accepted."); }
    catch (ArgumentException) { }
    try { await output.SendAudioAsync(new(default, default) { TrackId = 1 }, default); throw new Exception("Unknown audio accepted."); }
    catch (ArgumentException) { }
    byte[] large = [0, 0, 1, 0x65, .. new byte[70000], 77];
    for (int i = 0; i < 3; ++i)
    {
        var time = TimeSpan.FromMilliseconds(i * 120);
        await output.SendVideoAsync(new(new byte[] { 0, 0, 1, 0x26, 1, 11 }, time), default);
        await output.SendVideoAsync(new(large, time + TimeSpan.FromMilliseconds(10)) { TrackId = 255 }, default);
        await output.SendAudioAsync(new(new byte[] { 0xf8, 22 }, time), default);
        await output.SendAudioAsync(new(new byte[] { 0xf8, 33 }, time) { TrackId = 7 }, default);
        await output.SendAudioAsync(new(new byte[] { 44 }, time) { TrackId = 255 }, default);
    }
    await output.CloseAsync(default);
    byte[] bytes = File.ReadAllBytes(path);
    Require(bytes.AsSpan().IndexOf((byte[])[0x0a, 4, .. "eng"u8, 0]) >= 0, "Missing language.");
    int pcrCount = 0;
    for (int i = 0; i < bytes.Length; i += 188)
    {
        if ((bytes[i + 3] & 0x20) == 0 || bytes[i + 4] == 0 || (bytes[i + 5] & 16) == 0) continue;
        Require((bytes[i + 1] & 31) == 1 && bytes[i + 2] == 0, "PCR on unexpected PID.");
        ++pcrCount;
    }
    Require(pcrCount == 3, "Unexpected PCR count.");
    Check(0, 0, 11, 22);
    Check(0, 7, 11, 33);
    Check(255, 255, 77, 44);
    Check(255, 0, 77, 22);
    Check(1, 1, 0, 0);

    // Opting into AVC recovery must not expose untimed HEVC to existing TS consumers.
    var packets = bytes.Chunk(188).ToArray();
    var first = packets.First(p => (p[1] & 0x5f) == 0x41 && p[2] == 0); // HEVC on PID 0x100
    int pes = 5 + first[4];
    first[pes + 7] = 0;
    first.AsSpan(pes + 9, first[pes + 8]).Fill(0xff);
    byte[] untimed = [.. packets.SelectMany(p => p)];
    foreach (var reader in new[] { new TransportStreamReader(0, 0),
        new TransportStreamReader(0, 0) { IncludeUntimedAvc = true },
        new TransportStreamReader(0, 0) { IncludeUntimedHevc = true } })
    {
        int withoutPts = 0, withPts = 0;
        void Count(bool video, ReadOnlySpan<byte> data, TimeSpan? pts, TimeSpan? dts, bool lost)
        {
            if (!video) return;
            if (pts.HasValue) withPts++;
            else if (!dts.HasValue) withoutPts++;
        }
        reader.Push(untimed, Count);
        reader.Finish(Count);
        Require(withPts == 2 && withoutPts == (reader.IncludeUntimedHevc ? 1 : 0), "Unexpected untimed HEVC output.");
    }

    void Check(byte videoId, byte audioId, byte picture, byte sound)
    {
        var reader = new TransportStreamReader(videoId, audioId);
        int videos = 0, audios = 0;
        void Receive(bool video, ReadOnlySpan<byte> data, TimeSpan? pts, TimeSpan? dts, bool lost)
        {
            int n = video ? videos++ : audios++;
            Require(!lost && data[^1] == (video ? picture : sound), "Crossed tracks or continuity error.");
            Require(pts == TimeSpan.FromMilliseconds(120 * n + (video && videoId == 255 ? 10 : 0)), "Unexpected PTS.");
            if (video && videoId == 255)
                Require(data.Length == large.Length + 6 + (n == 0 ? 5 : 0), "Incorrect AUD or header.");
            if (!video && audioId != 255)
                Require(data[1] == (n == 0 ? 0xf0 : 0xe0), "Opus pre-skip crossed tracks.");
            if (!video && audioId == 255)
                Require(data.Length == 8 && data[2] == 0x4c, "Incorrect ADTS header.");
        }
        for (int i = 0; i < bytes.Length; i += 317)
            reader.Push(bytes.AsSpan(i, Math.Min(317, bytes.Length - i)), Receive);
        reader.Finish(Receive);
        Require(videos == (picture == 0 ? 0 : 3) && audios == (sound == 0 ? 0 : 3), "Unexpected unit counts.");
    }
    Console.WriteLine("PASS MPEG-TS track selection, timing, PMT, PCR, codec state and invalid inputs");
}
finally { File.Delete(path); }

if (args.Length == 2)
    await Loopback(File.ReadAllBytes(args[0]), args[1]);

// See docs/ts-multitrack.md for the two-video, two-audio FFmpeg fixture.
async Task Loopback(byte[] fixture, string recording)
{
    var units = new List<(bool Video, StreamSample Sample)>();
    foreach (byte index in new byte[] { 0, 1 })
    {
        var reader = new TransportStreamReader(index, index);
        void Read(bool video, ReadOnlySpan<byte> data, TimeSpan? pts, TimeSpan? dts, bool lost)
        {
            Require(pts != null && !lost, "Invalid fixture.");
            if (!video)
            {
                Require(((data[3] & 3) << 11 | data[4] << 3 | data[5] >> 5) == data.Length, "Use one AAC packet per PES.");
                data = data[7..];
            }
            units.Add((video, new StreamSample(data.ToArray(), pts!.Value) { TrackId = index == 0 ? (byte)0 : (byte)7 }));
        }
        reader.Push(fixture, Read);
        reader.Finish(Read);
    }

    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    var token = timeout.Token;
    var observer = new ToneObserver();
    await using var input = new SrtListener { VideoTrackId = 7, AudioTrackId = 7, PlaybackObserver = observer };
    input.Start(IPAddress.Loopback, 0);
    while (input.Endpoint == null) await Task.Delay(10, token);
    using var sender = new SrtStreamSession($"srt://127.0.0.1:{input.Endpoint.Port}");
    using var file = new TransportStreamRecording(recording);
    var publish = new StreamPublishFormat(avc, aac)
    {
        AdditionalVideoTracks = [new(7, avc with { Width = 320, Height = 180 })],
        AdditionalAudioTracks = [new(7, aac, Language: "jpn")]
    };
    await sender.PublishAsync(publish, token);
    await file.PublishAsync(publish, token);
    bool picture = false;
    var clock = Stopwatch.StartNew();
    foreach (var (video, sample) in units.OrderBy(u => u.Sample.PresentationTime))
    {
        var delay = sample.PresentationTime - clock.Elapsed;
        if (delay > TimeSpan.Zero) await Task.Delay(delay, token);
        if (video)
        {
            await sender.SendVideoAsync(sample, token);
            await file.SendVideoAsync(sample, token);
        }
        else
        {
            await sender.SendAudioAsync(sample, token);
            await file.SendAudioAsync(sample, token);
        }
        if (input.GetVideo() is { } decoded)
        {
            Require(decoded is { Width: 320, Height: 180 }, "Incorrect SRT video selection.");
            picture = true;
        }
    }
    await file.CloseAsync(token);
    await sender.CloseAsync(token);
    await input.DisposeAsync();
    Require(picture && observer.Frames >= 10 && observer.Samples >= 48000 && observer.Frequency is > 850 and < 910,
        $"Decoded picture={picture}, frames={observer.Frames}, samples={observer.Samples}, Hz={observer.Frequency}");
    Console.WriteLine($"PASS SRT 320x180, {observer.Frames} frames, {observer.Samples} samples, {observer.Frequency:F1} Hz");
}

static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidDataException(message);
}

sealed class ToneObserver : IStreamPlaybackObserver
{
    public int Frames, Samples;
    private int crossings;
    private short previous;
    public double Frequency => crossings * 48000.0 / Samples;
    public void OnVideoFrame(TimeSpan presentationTime) => ++Frames;
    public void OnAudioBuffer(TimeSpan presentationTime, ReadOnlySpan<short> samples, int sampleRate, int channels)
    {
        for (int i = 0; i < samples.Length; i += channels)
        {
            if (previous <= 0 && samples[i] > 0) ++crossings;
            previous = samples[i];
            ++Samples;
        }
    }
}
