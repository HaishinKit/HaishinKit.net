using HaishinKit.Codecs;
using HaishinKit.Playback;
using HaishinKit.Streaming;
using HaishinKit.Containers.MpegTs;
using HaishinKit.Mixer.Screens;

async Task Wait(FileMediaPlayer player, Func<bool> condition, string error)
{
    for (int i = 0; i < 500; i++)
    {
        if (player.Failed || player.AudioUnavailable) throw new IOException("SDK file playback failed: " + error);
        if (condition()) return;
        await Task.Delay(20);
    }
    throw new IOException(error);
}
var folder = Path.Combine(Path.GetTempPath(), "sdk-file-validation-" + Guid.NewGuid());
Directory.CreateDirectory(folder);
try
{
    foreach (var bytes in new[] { Array.Empty<byte>(), new byte[] { 0, 0, 0, 8, 109, 111, 111, 118 } })
    {
        var path = Path.Combine(folder, "invalid.mp4"); await File.WriteAllBytesAsync(path, bytes);
        await using var invalid = new FileMediaPlayer(path);
        await invalid.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        if (!invalid.Failed || invalid.Latest != null) throw new IOException("Invalid file did not fail cleanly.");
        // The worker has stopped. Exercise the player's actual buffer settings without a native decoder.
        if (bytes.Length == 0)
        {
            var buffer = invalid.Audio;
            buffer.Reset();
            for (int i = 0; i <= 400; i++)
                buffer.AddAudio(TimeSpan.FromMilliseconds(i * 20), Enumerable.Repeat((short)(i + 1), 1920).ToArray());
            buffer.Present(TimeSpan.FromMilliseconds(40));
            for (int i = 0; i < 12; i++)
            {
                var block = new short[1920];
                buffer.Mix(block, 100);
                // Eight seconds retains exactly 400 blocks. Hold video still past the 100 ms correction window.
                short expected = i == 0 ? (short)0 : (short)(i + 1);
                if (block.AsSpan().IndexOfAnyExcept(expected) >= 0)
                    throw new IOException($"File audio retention or monotonic clock failed at block {i}.");
            }
            Console.WriteLine("PASS: file player retains eight seconds and does not rewind with stalled video");
        }
        invalid.Dispose(); invalid.Dispose();
        await using var asset = new AssetScreenObject(path);
        await asset.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        if (!asset.Failed || asset.IsReading || asset.GetFrame(0) != null || asset.GetAudio(0, 960) != null)
            throw new IOException("Invalid asset retained audio or video.");
    }
    Console.WriteLine("PASS: empty/malformed file failure, completion and repeated disposal");
    var ts = Path.Combine(folder, "registered.ts");
    await CheckFileRegistry(ts);
    await FileDrainCheck.Run(ts);
    await FilePictureCheck.Run(Path.Combine(folder, "pictures.ts"));
    if (args.Length == 0) return;
    var registry = args.Length > 1
        ? CodecCapabilities.CreateHardwareDecoderRegistry(args[1], VideoStreamCodec.H264AnnexB)
        : new VideoCodecRegistry();
    if (args.Length == 1) registry.Register(new TestFactory("skip", available: false));
    foreach (var name in new[] { "stereo.mp4", "fragmented.mp4", "mono.ts" })
    {
        var player = new FileMediaPlayer(Path.Combine(args[0], name), videoDecoders: registry);
        try
        {
            await Wait(player, () => player.Latest != null && player.Audio.Decoded, "No decoded file audio/video");
            var first = player.Latest;
            await Wait(player, () => !ReferenceEquals(first, player.Latest), "Video did not advance");
            var pcm = new short[1920]; bool signal = false;
            for (int i = 0; i < 50; i++)
            {
                Array.Clear(pcm); player.Audio.Mix(pcm, 100);
                signal |= pcm.Any(x => Math.Abs((int)x) > 100);
                await Task.Delay(20);
            }
            if (!signal) throw new IOException("SDK layer PCM is silent");
            player.Paused = true; await Task.Delay(100);
            var held = player.Latest; await Task.Delay(160);
            if (!ReferenceEquals(held, player.Latest)) throw new IOException("Paused file continued presenting");
            player.Paused = false;
            await Wait(player, () => !ReferenceEquals(held, player.Latest), "Resume failed");
            await Wait(player, () => player.CompletedLoops >= 2, "Loop did not drain/reset/restart");
            player.Paused = true;
        }
        finally { await player.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)); }
        if (player.Latest != null || !player.Completion.IsCompleted) throw new IOException("Disposed player retained frames or worker");
        Console.WriteLine("PASS SDK player: " + name + " frames, PCM, pause/resume, two loops and asynchronous teardown");
    }
    await using (var once = new FileMediaPlayer(Path.Combine(args[0], "stereo.mp4"), loop: false))
    {
        await once.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        if (once.Failed || once.CompletedLoops != 1 || once.Latest == null) throw new IOException("Single-play did not finish");
    }
    Console.WriteLine("PASS: non-looping file playback completes once");
    var clip = new AssetScreenObject(Path.Combine(args[0], "stereo.mp4"), loop: true, videoDecoders: registry);
    var placement = new ScreenPlacement(8, 4, 320, 320, Fit: true);
    var main = clip.CreateScreenObject(Guid.NewGuid(), "Clip", placement, 1, includeAudio: true);
    var preview = clip.CreateScreenObject(Guid.NewGuid(), "Preview", placement, 2);
    var screen = new Screen([main, preview]);
    try
    {
        for (int i = 0; i < 250 && (clip.Latest == null || !clip.AudioDecoded) && !clip.Failed; i++) await Task.Delay(20);
        if (!clip.IsReading || !clip.IsLooping || preview.Audio != null ||
            screen.VideoAt(0) is not [{ X: 8, Y: 74, DrawWidth: 320, DrawHeight: 180 }, _])
            throw new IOException("Asset video placements or audio selection changed");
        bool audible = false;
        for (int i = 0; i < 80 && !audible; i++)
        {
            var tracks = screen.AudioAt(i * 960, 960);
            if (tracks is not [{ Channels: 2, Samples.Length: 1920 }]) throw new IOException("Invalid asset PCM");
            var block = tracks[0].Samples.ToArray();
            if (!screen.AudioAt(i * 960, 960)[0].Samples.Span.SequenceEqual(block))
                throw new IOException("Repeated mixer block consumed new PCM");
            audible = block.Any(x => Math.Abs((int)x) > 100);
            await Task.Delay(20);
        }
        if (!audible) throw new IOException("Asset audio is silent");

        // The first two 882-frame pulls at 44.1 kHz overlap by 34 frames at 48 kHz.
        var firstWindow = screen.AudioAt(96000, 977)[0].Samples.ToArray();
        var overlap = firstWindow.AsSpan(943 * 2).ToArray();
        if (!overlap.Any(x => Math.Abs((int)x) > 100))
            throw new IOException("Asset test requires audible PCM at the window boundary");
        var secondWindow = screen.AudioAt(96943, 994)[0].Samples.ToArray();
        if (!secondWindow.AsSpan(0, overlap.Length).SequenceEqual(overlap))
            throw new IOException("Resampling consumed the overlapping asset PCM twice");
        if (!screen.AudioAt(96944, 10)[0].Samples.Span.SequenceEqual(secondWindow.AsSpan(2, 20)) ||
            !screen.AudioAt(96943, 994)[0].Samples.Span.SequenceEqual(secondWindow))
            throw new IOException("A contained audio request advanced the asset cursor");
        clip.Paused = true;
        await Task.Delay(100);
        var held = clip.Latest;
        await Task.Delay(100);
        if (!screen.AudioAt(96000, 960).IsEmpty || held == null || !ReferenceEquals(held, clip.Latest))
            throw new IOException("Pause should retain video and suppress audio");
        clip.Paused = false;
        for (int i = 0; i < 150 && ReferenceEquals(held, clip.Latest); i++) await Task.Delay(20);
        if (ReferenceEquals(held, clip.Latest)) throw new IOException("Asset did not resume");
    }
    finally { clip.Dispose(); await clip.DisposeAsync(); }
    if (!screen.VideoAt(2).IsEmpty || !screen.AudioAt(97000, 960).IsEmpty || clip.IsReading)
        throw new IOException("Disposed asset still contributes to its screen");
    Console.WriteLine("PASS: asset placement, opt-in stereo audio, repeated block, pause/resume and disposal");
    var unsupported = await File.ReadAllBytesAsync(Path.Combine(args[0], "fragmented.mp4"));
    int entry = unsupported.AsSpan().IndexOf("mp4a"u8);
    if (entry < 0) throw new IOException("Missing audio track fixture");
    unsupported[entry] = (byte)'x';
    var unsupportedPath = Path.Combine(folder, "unsupported-audio.mp4");
    await File.WriteAllBytesAsync(unsupportedPath, unsupported);
    await using (var player = new FileMediaPlayer(unsupportedPath, loop: false))
    {
        await player.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        if (player.Failed || !player.AudioUnavailable || player.Latest == null)
            throw new IOException("Unsupported audio did not preserve playable video");
    }
    Console.WriteLine("PASS: unsupported MP4 audio is reported while video remains playable");
}
finally { Directory.Delete(folder, true); }

static async Task CheckFileRegistry(string path)
{
    using (var output = new TransportStreamRecording(path))
    {
        await output.PublishAsync(new(new(VideoStreamCodec.H264AnnexB, 16, 16, 30, default),
            new(AudioStreamCodec.AacRaw, 48000, 2, new byte[] { 0x11, 0x90 })), default);
        await output.SendVideoAsync(new(new byte[] { 0, 0, 0, 1, 0x65, 0x80 }, TimeSpan.Zero)
            { IsKeyFrame = true }, default);
        await output.CloseAsync(default);
    }
    var codecs = new VideoCodecRegistry();
    var selected = new TestFactory("selected");
    codecs.Register(new TestFactory("skip", available: false));
    codecs.Register(selected);
    codecs.Register(new TestFactory("later", fail: true));
    await using (var player = new FileMediaPlayer(path, loop: false, videoDecoders: codecs))
    {
        await player.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        if (player.Failed || player.Latest?.Width != 16 || selected.Created != 1 || selected.Drained != 1)
            throw new IOException("File player bypassed its H.264 registration or failed to drain.");
    }
    await using (var asset = new AssetScreenObject(path, loop: true, videoDecoders: codecs))
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (asset.IsReading && asset.CompletedLoops < 2) await Task.Delay(10, timeout.Token);
        if (asset.Failed || asset.Latest?.Width != 16 || selected.Created != 2 || selected.Resets == 0)
            throw new IOException("Looping asset did not use and reset the selected file decoder.");
    }
    var failing = new VideoCodecRegistry();
    failing.Register(new TestFactory("fail", fail: true));
    failing.Register(selected);
    await using var rejected = new AssetScreenObject(path, videoDecoders: failing);
    await rejected.Completion.WaitAsync(TimeSpan.FromSeconds(5));
    if (!rejected.Failed || selected.Created != 2) throw new IOException("Failed file selection silently fell back.");
    Console.WriteLine("PASS: file decoder registration priority, loop reset, drain and setup failure");
}

sealed class TestFactory(string identifier, bool available = true, bool fail = false) : IVideoDecoderFactory
{
    public string Identifier => identifier;
    public IReadOnlyCollection<VideoStreamCodec> Codecs => [VideoStreamCodec.H264AnnexB];
    public bool IsAvailable(VideoStreamCodec codec) => available;
    public int Created, Drained, Resets;
    public IVideoDecoder Create(VideoStreamCodec codec, VideoDecoderOutput output)
    {
        if (!available || fail) throw new NotSupportedException(identifier);
        Interlocked.Increment(ref Created);
        return new Decoder(this, output);
    }

    sealed class Decoder(TestFactory owner, VideoDecoderOutput output) : IVideoDecoder
    {
        TimeSpan? pending;
        public void Push(ReadOnlySpan<byte> data, TimeSpan presentationTime, TimeSpan? decodeTime = null) =>
            pending = presentationTime;
        public void Reset()
        {
            pending = null;
            Interlocked.Increment(ref owner.Resets);
        }
        public void Drain()
        {
            Interlocked.Increment(ref owner.Drained);
            if (pending is { } pts) output(new ScreenFrame(new byte[384], 16, 16), pts, TimeSpan.Zero);
        }
        public void Dispose() { }
    }
}
