using System.Buffers.Binary;
using HaishinKit.Mixer.Recording;
using HaishinKit.Streaming;
using HaishinKit.Codecs;
using HaishinKit.Playback;

static void Require(bool condition, string error)
{
    if (!condition) throw new InvalidDataException(error);
}

static async Task Reject<T>(Func<Task> action) where T : Exception
{
    try { await action(); }
    catch (T) { return; }
    throw new InvalidDataException($"Expected {typeof(T).Name}");
}

// Synthetic fixtures: two red 160x96 baseline x264 pictures (IDR, P), and raw stereo AAC-LC silence.
var idr = Convert.FromHexString(
    "000000010910000000016742C00BD9028DB0110000030001000003003C0F142A480000000168" +
    "CB83CB200000016588840AF118A00024031C00043AE3800097C49C9C9C9C9C9C9C9C9D75D75D" +
    "75D75D75D75D75D75D75D75D75D75D75D75D75D75D75D75D75D75D75D75D75D75D75E0");
var delta = Convert.FromHexString("000000010930000001419A3813E0F6");
var silence = Convert.FromHexString("211004608C1C");
var format = new StreamPublishFormat(new(VideoStreamCodec.H264AnnexB, 160, 96, 30, default),
    new(AudioStreamCodec.AacRaw, 48000, 2, new byte[] { 0x11, 0x90 }));
var directory = Directory.CreateTempSubdirectory("mp4-recording-");
try
{
    foreach (bool fragmented in new[] { false, true })
    {
        var path = Path.Combine(directory.FullName, $"unsupported-{fragmented}.mp4");
        using IStreamSession single = fragmented ? new FragmentedMp4Recording(path, true) : new Mp4Recording(path);
        await Reject<NotSupportedException>(() => single.PublishAsync(format with
        {
            AdditionalAudioTracks = [new(1, format.Audio)]
        }, default));
        Require(!File.Exists(path), "Unexpected file after rejecting multiple audio tracks.");
    }

    foreach (var mode in new[] { MediaRecordingTracks.AudioVideo, MediaRecordingTracks.Video, MediaRecordingTracks.Audio })
    {
        string path = Path.Combine(directory.FullName, $"{mode}.mp4");
        using var session = new Mp4Recording(path, mode);
        var selected = format with
        {
            Video = mode == MediaRecordingTracks.Audio ? format.Video with { Codec = VideoStreamCodec.Vp9 } : format.Video,
            Audio = mode == MediaRecordingTracks.Video ? format.Audio with { Codec = AudioStreamCodec.Opus } : format.Audio
        };
        await session.PublishAsync(selected, default);
        await Reject<ArgumentException>(() => session.SendVideoAsync(new(idr, default) { TrackId = 1 }, default));
        await Reject<ArgumentException>(() => session.SendAudioAsync(new(silence, default) { TrackId = 1 }, default));
        var start = TimeSpan.FromSeconds(77);
        for (int i = 0; i < 8; i++)
        {
            // Exercise different track starts and an intentionally delayed second picture.
            await session.SendAudioAsync(new(silence, start + TimeSpan.FromTicks(i * 1024L * TimeSpan.TicksPerSecond / 48000)), default);
            if (i is 1 or 2 or 3)
            {
                bool sent = await session.SendVideoAsync(new(i == 2 ? delta : idr,
                    start + TimeSpan.FromMilliseconds(i switch { 1 => 20, 2 => 70, _ => 105 })), default);
                Require(sent == mode.HasFlag(MediaRecordingTracks.Video), "Disabled video track accepted a picture.");
            }
        }
        Require(!File.Exists(path), "Published before close.");
        await session.CloseAsync(default);
        await session.CloseAsync(default);
        Require(session.Saved && session.Completion.IsCompletedSuccessfully, "Failed to commit a complete MP4.");
        byte[] data = File.ReadAllBytes(path);
        Require(data.AsSpan().IndexOf("moov"u8) > data.AsSpan().IndexOf("mdat"u8) &&
            data.AsSpan().IndexOf("ftyp"u8) == 4 && data.AsSpan().IndexOf("moof"u8) == -1, "Expected flat MP4.");
        Require((data.AsSpan().IndexOf("avc1"u8) >= 0) == mode.HasFlag(MediaRecordingTracks.Video) &&
            (data.AsSpan().IndexOf("mp4a"u8) >= 0) == mode.HasFlag(MediaRecordingTracks.Audio), "Unexpected streams.");
        if (mode.HasFlag(MediaRecordingTracks.Video))
        {
            int times = data.AsSpan().IndexOf("stts"u8);
            Require(BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(times + 16)) == 500_000 &&
                BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(times + 24)) == 350_000, "Lost irregular frame times.");
            int keys = data.AsSpan().IndexOf("stss"u8);
            Require(BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(keys + 8)) == 2 &&
                BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(keys + 16)) == 3, "Invalid IDR index.");
        }
        if (mode == MediaRecordingTracks.AudioVideo)
        {
            using var reader = new MemoryStream(data);
            using var decoder = new TimestampDecoder();
            using var audioReader = new FileMediaAudioDecoder(new FileMediaAudioBuffer(), () => { });
            new Mp4VideoTrack(reader).Decode(decoder, audioReader, default);
            Require(decoder.Times.SequenceEqual(new[] { 20, 70, 105 }.Select(t => TimeSpan.FromMilliseconds(t))),
                "SDK playback lost the initial delay between tracks.");
            int edit = data.AsSpan().IndexOf("elst"u8);
            Require(edit > 0 && BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(edit + 12)) == 200_000,
                "Lost relative audio/video start.");
        }
        await Reject<InvalidOperationException>(() => session.SendAudioAsync(new(silence, start), default));
        using var collision = new Mp4Recording(path);
        await Reject<IOException>(() => collision.PublishAsync(format, default));
    }

    // The 100 ns clock needs version 1 headers after about seven minutes.
    string longPath = Path.Combine(directory.FullName, "long.mp4");
    using (var session = new Mp4Recording(longPath, MediaRecordingTracks.Video))
    {
        await session.PublishAsync(format, default);
        // 240 seconds also exceeds Int32.MaxValue ticks in a single unsigned stts entry.
        for (int i = 0; i <= 2; i++)
            await session.SendVideoAsync(new(idr, TimeSpan.FromSeconds(i * 240)), default);
        await session.CloseAsync(default);
        byte[] data = File.ReadAllBytes(longPath);
        foreach (string name in new[] { "mvhd", "tkhd", "mdhd" })
        {
            int index = data.AsSpan().IndexOf(System.Text.Encoding.ASCII.GetBytes(name));
            Require(index > 0 && data[index + 4] == 1, $"Truncated long {name}.");
        }
        using var reader = new MemoryStream(data);
        using var decoder = new TimestampDecoder();
        using var audioReader = new FileMediaAudioDecoder(new FileMediaAudioBuffer(), () => { });
        new Mp4VideoTrack(reader).Decode(decoder, audioReader, default);
        Require(decoder.Times.SequenceEqual(new[] { 0, 240, 480 }.Select(t => TimeSpan.FromSeconds(t))),
            "Large unsigned sample interval was lost during playback.");
    }

    // Exercise the shared metadata writer with the existing fragmented transport.
    string fragmentsPath = Path.Combine(directory.FullName, "fragments.mp4");
    using (var fragmented = new FragmentedMp4Recording(fragmentsPath, true))
    {
        await fragmented.PublishAsync(format, default);
        var early = silence.ToArray();
        await fragmented.SendAudioAsync(new(early, TimeSpan.Zero), default);
        Array.Fill(early, (byte)0xff); // The caller can recycle data as soon as SendAudioAsync completes.
        await fragmented.SendVideoAsync(new(idr, TimeSpan.Zero), default);
        await fragmented.CloseAsync(default);
        var data = File.ReadAllBytes(fragmentsPath);
        int moof = data.AsSpan().IndexOf("moof"u8) - 4;
        Require(fragmented.Saved && moof > 0, "Fragmented recording lost its movie fragments.");
        uint Field(int offset) => BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(moof + offset));
        Require(Field(0) == 100 && Field(20) == 1 && Field(44) == 2 && Field(84) == 108 &&
            Field(88) == 1024L * TimeSpan.TicksPerSecond / 48000 && Field(92) == silence.Length &&
            Field(96) == 0x02000000 && Field(100) == 8 + silence.Length &&
            data.AsSpan(moof + 108, silence.Length).SequenceEqual(silence), "Early AAC lost or fragment header corrupt.");
        moof += 108 + silence.Length;
        Require(Field(0) == 100 && Field(20) == 2 && Field(44) == 1 && Field(84) == 108 &&
            Field(88) == TimeSpan.TicksPerSecond / 30 && Field(92) == data.Length - moof - 108 &&
            Field(96) == 0x02000000 && Field(100) == Field(92) + 8, "Bad video fragment header.");
    }

    // Limit the measurement to steady state within an index page. Cross page boundaries
    // separately, then verify metadata still refers to the right frames.
    foreach (bool fragmented in new[] { false, true })
    {
        var path = Path.Combine(directory.FullName, $"index-{fragmented}.mp4");
        using IStreamSession output = fragmented ? new FragmentedMp4Recording(path, true) : new Mp4Recording(path);
        await output.PublishAsync(format, default);
        void WritePair(int i)
        {
            var time = TimeSpan.FromMilliseconds(i * 40);
            var frame = (i & 1) == 0 ? idr : delta;
            if (!output.SendVideoAsync(new(frame, time), default).GetAwaiter().GetResult())
                throw new IOException("Skipped video sample.");
            output.SendAudioAsync(new(silence, time), default).GetAwaiter().GetResult();
        }
        for (int i = 0; i < 512; i++) WritePair(i);
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 512; i < 2560; i++) WritePair(i);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Require(allocated == 0, $"Steady-state MP4 (fragmented={fragmented}) allocated {allocated} bytes.");
        Console.WriteLine($"PASS: MP4 (fragmented={fragmented}), 2048 video/AAC pairs, {allocated} B");
        if (!fragmented)
            for (int i = 2560; i < 8194; i++) WritePair(i);
        await output.CloseAsync(default);
        if (fragmented) continue;
        var data = File.ReadAllBytes(path);
        int keys = data.AsSpan().IndexOf("stss"u8);
        int size = data.AsSpan().IndexOf("stsz"u8);
        Require(BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(size + 12)) == 8194 &&
            BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(keys + 8)) == 4097 &&
            BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(keys + 12 + 4096 * 4)) == 8193,
            "Long recording lost sample index entries.");
    }

    foreach (string test in new[] { "partial", "empty", "cancel", "cancel-send", "dispose", "send-error", "audio-error", "sps", "pps", "race" })
    {
        string path = Path.Combine(directory.FullName, test + ".mp4");
        using var session = new Mp4Recording(path);
        await session.PublishAsync(format, default);
        if (test != "empty") await session.SendVideoAsync(new(idr, TimeSpan.Zero), default);
        if (test is not ("empty" or "partial")) await session.SendAudioAsync(new(silence, TimeSpan.Zero), default);
        switch (test)
        {
            case "dispose": session.Dispose(); break;
            case "cancel": await Reject<OperationCanceledException>(() => session.CloseAsync(new(true))); break;
            case "cancel-send":
                await Reject<OperationCanceledException>(() => session.SendVideoAsync(new(delta, TimeSpan.FromSeconds(1)), new(true)));
                break;
            case "audio-error":
                await Reject<InvalidDataException>(() => session.SendAudioAsync(new(silence, TimeSpan.Zero), default));
                break;
            case "send-error":
                await Reject<InvalidDataException>(() => session.SendVideoAsync(new(delta, TimeSpan.Zero), default));
                break;
            case "sps":
            case "pps":
                // The same parameter sets may be repeated, but a different one needs a new sample entry.
                await session.SendVideoAsync(new(idr, TimeSpan.FromSeconds(1)), default);
                byte[] update = test == "sps" ? Convert.FromHexString("0000016742C01F") : Convert.FromHexString("000001685380");
                await Reject<InvalidDataException>(() => session.SendVideoAsync(new(update, TimeSpan.FromSeconds(2)), default));
                break;
            case "race":
                File.WriteAllText(path, "other writer");
                await Reject<IOException>(() => session.CloseAsync(default));
                Require(File.ReadAllText(path) == "other writer", "Competing MP4 was overwritten.");
                break;
            default: await session.CloseAsync(default); break;
        }
        Require(session.Completion.IsCompleted && !session.Saved && (test == "race" || !File.Exists(path)),
            $"Unexpected final state after {test}.");
        Task closed = session.CloseAsync(default);
        if (test is "cancel" or "cancel-send")
        {
            Require(session.Completion.IsCanceled, $"Cancellation reported as success after {test}.");
            await Reject<OperationCanceledException>(() => closed);
        }
        else if (test is "audio-error" or "send-error" or "sps" or "pps" or "race")
        {
            Require(session.Completion.IsFaulted, $"Failure reported as success after {test}.");
            if (test == "race") await Reject<IOException>(() => closed);
            else await Reject<InvalidDataException>(() => closed);
            Require(ReferenceEquals(closed.Exception!.InnerException, session.Completion.Exception!.InnerException),
                "Repeated close lost the original failure.");
        }
        else Require(session.Completion.IsCompletedSuccessfully && closed.IsCompletedSuccessfully,
            $"Unexpected completion failure after {test}.");
    }
    Require(!Directory.EnumerateFiles(directory.FullName, "*.tmp").Any(), "Leaked staging file.");
    Console.WriteLine("PASS: flat MP4, timing, sync index, selected tracks, incomplete recordings, cancellation, collisions and cleanup.");
    if (args is ["--keep"]) Console.WriteLine(directory.FullName);
}
finally
{
    if (args is not ["--keep"]) directory.Delete(true);
}

sealed class TimestampDecoder : IVideoDecoder
{
    public List<TimeSpan> Times { get; } = [];
    public void Push(ReadOnlySpan<byte> data, TimeSpan presentationTime, TimeSpan? decodeTime = null) => Times.Add(presentationTime);
    public void Reset() => Times.Clear();
    public void Drain() { }
    public void Dispose() { }
}
