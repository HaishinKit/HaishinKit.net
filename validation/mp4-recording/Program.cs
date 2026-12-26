using System.Buffers.Binary;
using HaishinKit.Mixer.Recording;
using HaishinKit.Streaming;
using HaishinKit.Codecs;
using HaishinKit.Playback;

static void Require(bool condition, string error)
{
    if (!condition) throw new InvalidDataException(error);
}

static async Task<T> Reject<T>(Func<Task> action) where T : Exception
{
    try { await action(); }
    catch (T error) { return error; }
    throw new InvalidDataException($"Expected {typeof(T).Name}");
}

static bool Saved(IStreamSession session) =>
    session is Mp4Recording { Saved: true } or FragmentedMp4Recording { Saved: true };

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

    // Both portable writers use a single avc1 entry, even when each sample has its own fragment.
    byte[] sps = [0, 0, 1, 0x67, 0x42, 0, 30, 0x80];
    byte[] pps = [0, 0, 0, 1, 0x68, 0x80];
    byte[] key = [0, 0, 1, 0x65, 0x80];
    byte[] changedSps = [0, 0, 1, 0x67, 0x42, 0, 31, 0x80];
    byte[] changedPps = [0, 0, 1, 0x68, 0xc0];
    byte[] headers = [.. sps, .. pps];
    var configured = format with { Video = format.Video with { DecoderConfiguration = headers } };
    foreach (bool fragmented in new[] { true, false })
    {
        IStreamSession Create(string path) => fragmented ? new FragmentedMp4Recording(path, false) :
            new Mp4Recording(path, MediaRecordingTracks.Video);
        foreach (byte[] invalid in new byte[][]
        {
            [.. headers, .. changedSps], [.. headers, .. changedPps],
            [0, 0, 1, 0xe7, 0x42, 0, 30, 0x80], [0, 0, 1, 0xe8, 0x80],
            [0, 0, 1, 0x67, 0x42, 0, 30, 0, 0], [0, 0, 1, 0x68, 0, 0],
            [.. sps, .. new byte[ushort.MaxValue], 0x80]
        })
        {
            using var session = Create(Path.Combine(directory.FullName, "bad-header.mp4"));
            await Reject<InvalidDataException>(() => session.PublishAsync(format with
            {
                Video = format.Video with { DecoderConfiguration = invalid }
            }, default));
            Require(!Directory.EnumerateFiles(directory.FullName, "*.tmp").Any(), "Invalid header opened a staging file.");
        }

        foreach (var (name, publication, afterIdr, bytes) in new (string, StreamPublishFormat, bool, byte[])[]
        {
            ("changed-sps", configured, true, [.. changedSps, .. key]),
            ("changed-pps", configured, true, changedPps),
            ("changed-after-picture", configured, true, [.. key, .. changedPps]),
            ("delta-first", configured, false, delta),
            ("delta-then-idr", configured, false, [.. delta, .. key]),
            ("mixed-slices", configured, true, [.. key, .. delta]),
            ("missing-first-prefix", configured, false, [0x41, 0x80, .. key]),
            ("partition-then-idr", configured, true, [0, 0, 1, 0x42, 0x80, .. key]),
            ("idr-then-partition", configured, true, [.. key, 0, 0, 1, 0x42, 0x80]),
            ("partition-a", configured, true, [0, 0, 1, 0x42, 0x80]),
            ("partition-b", configured, true, [0, 0, 1, 0x43, 0x80]),
            ("partition-c", configured, true, [0, 0, 1, 0x44, 0x80]),
            ("empty-idr", configured, false, [0, 0, 1, 0x65, 0, 0]),
            ("damaged-idr", configured, false, [0, 0, 1, 0xe5, 0x80]),
            ("empty-delta", configured, true, [0, 0, 1, 0x41, 0, 0, .. key]),
            ("damaged-delta", configured, true, [0, 0, 1, 0xc1, 0x80]),
            ("missing-prefix", configured, true, [0x65, 0x80]),
            ("empty", configured, true, []),
            ("missing-pps", format, false, [.. sps, .. key]),
            ("missing-sps", format, false, [.. pps, .. key]),
            ("late-config", format, false, [.. key, .. headers]),
            ("bad-inline-pps", format, false, [.. sps, 0, 0, 1, 0x68, 0, 0, .. key])
        })
        {
            string path = Path.Combine(directory.FullName, $"{name}-{fragmented}.mp4");
            using var session = Create(path);
            await session.PublishAsync(publication, default);
            if (afterIdr) Require(await session.SendVideoAsync(new(key, TimeSpan.Zero), default), "First IDR dropped.");
            var error = await Reject<InvalidDataException>(() => session.SendVideoAsync(
                new(bytes, TimeSpan.FromMilliseconds(40)) { IsKeyFrame = true }, default));
            Require(session.Completion.IsFaulted, $"Send failure left recording active after {name}.");
            var closed = await Reject<InvalidDataException>(() => session.CloseAsync(default));
            session.Dispose();
            Require(ReferenceEquals(error, closed) && ReferenceEquals(session.Completion.Exception?.InnerException, error) &&
                !File.Exists(path) && !Saved(session), $"Lost failure or saved {name} (fragmented={fragmented}).");
        }

        // Split the actual x264 access unit. Repeated sets can differ in prefix length and zero padding.
        int ppsStart = idr.AsSpan().IndexOf((byte[])[0, 0, 0, 1, 0x68]);
        int sliceStart = idr.AsSpan().IndexOf((byte[])[0, 0, 1, 0x65]);
        string split = Path.Combine(directory.FullName, $"split-{fragmented}.mp4");
        using var output = Create(split);
        await output.PublishAsync(format, default);
        byte[] padded = [0, 0, .. idr.AsSpan(0, ppsStart), 0, 0];
        Require(!await output.SendVideoAsync(new(padded, default), default), "SPS counted as a picture.");
        Array.Clear(padded);
        Require(!await output.SendVideoAsync(new(idr[ppsStart..sliceStart], default), default), "PPS counted as a picture.");
        Require(await output.SendVideoAsync(new(idr[sliceStart..], default), default), "Split IDR dropped.");
        byte[] repeat = [.. idr.AsSpan(ppsStart + 1, sliceStart - ppsStart - 1), 0, 0, 0];
        Require(!await output.SendVideoAsync(new(repeat, default), default), "Duplicate PPS counted as a picture.");
        Require(await output.SendVideoAsync(new(idr, TimeSpan.FromMilliseconds(40)), default), "Repeated IDR dropped.");
        await output.CloseAsync(default);
        Require(Saved(output) && File.Exists(split), "Split configuration aborted recording.");
        Mp4ReadCheck.Run(split, fragmented);
        if (fragmented) CheckNalFraming(File.ReadAllBytes(split));
    }
    Console.WriteLine("PASS: flat and fragmented MP4 validate IDR, fixed SPS/PPS, split configuration, padding and damaged samples.");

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
            Mp4ReadCheck.CheckUnsupportedAudio(data);
            using var reader = new MemoryStream(data);
            using var decoder = new TimestampDecoder();
            using var audioReader = new FileMediaAudioDecoder(new FileMediaAudioBuffer(), () => { });
            new Mp4VideoTrack(reader).Decode(decoder, audioReader, default);
            Require(decoder.Times.SequenceEqual(new[] { 20, 70, 105 }.Select(t => TimeSpan.FromMilliseconds(t))),
                "SDK playback lost the initial delay between tracks.");
            int edit = data.AsSpan().IndexOf("elst"u8);
            Require(edit > 0 && BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(edit + 12)) == 200_000,
                "Lost relative audio/video start.");

            // Only audio needs fragments. A missing traf must not invalidate indexed video.
            byte[] mixed = [.. data, 0, 0, 0, 8, .. "moof"u8];
            mixed.AsSpan(data.AsSpan().LastIndexOf("stsz"u8) + 12, 4).Clear();
            using var mixedReader = new MemoryStream(mixed);
            using var mixedDecoder = new TimestampDecoder();
            var mixedTrack = new Mp4VideoTrack(mixedReader);
            mixedTrack.Decode(mixedDecoder, audioReader, default);
            Require(mixedTrack.AudioUnavailable && mixedDecoder.Times.SequenceEqual(decoder.Times) &&
                mixedDecoder.LastPicture.AsSpan().SequenceEqual(decoder.LastPicture),
                "Broken audio fragment prevented indexed video playback.");

            int audioChunk = data.AsSpan().LastIndexOf("stco"u8) + 12;
            BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(audioChunk), 1);
            decoder.Reset();
            var damaged = new Mp4VideoTrack(reader);
            damaged.Decode(decoder, audioReader, default);
            Require(damaged.AudioUnavailable && decoder.Times.Count == 3, "Bad AAC chunk offset prevented video playback.");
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
        CheckFragmentBoxes(data, moof);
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
        var data = File.ReadAllBytes(path);
        using var source = new MemoryStream(data);
        using var input = new CountingStream(source);
        _ = new Mp4VideoTrack(input);
        input.Position = 0;
        input.BytesRead = input.Reads = 0;
        before = GC.GetAllocatedBytesForCurrentThread();
        var track = new Mp4VideoTrack(input);
        allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        // The two 24-byte sample lists need about 384 KiB for
        // fragments (including growth), or 448 KiB with timing arrays for flat MP4.
        Require(allocated < (fragmented ? 448 : 496) * 1024, $"MP4 index (fragmented={fragmented}) allocated {allocated} bytes.");
        Require(input.BytesRead <= data.Length + 16384 && input.Reads * 1024 <= data.Length + 16384,
            $"Excessive index I/O: {input.Reads} reads, {input.BytesRead} B for {data.Length} B.");
        Console.WriteLine($"PASS: MP4 index (fragmented={fragmented}) including input buffers {allocated} B, {input.Reads} reads, {input.BytesRead} of {data.Length} B");
        using var decoder = new TimestampDecoder();
        using var audio = new FileMediaAudioDecoder(new FileMediaAudioBuffer(), () => { });
        track.Decode(decoder, audio, default);
        int count = fragmented ? 2560 : 8194;
        Require(!track.AudioUnavailable && decoder.Times.Count == count &&
            decoder.Times[^1] == TimeSpan.FromMilliseconds((count - 1) * 40), "Lost MP4 samples or timing.");
        if (fragmented) continue;
        int keys = data.AsSpan().IndexOf("stss"u8);
        int size = data.AsSpan().IndexOf("stsz"u8);
        Require(BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(size + 12)) == 8194 &&
            BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(keys + 8)) == 4097 &&
            BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(keys + 12 + 4096 * 4)) == 8193,
            "Long recording lost sample index entries.");
    }

    foreach (bool fragmented in new[] { false, true })
    foreach (string test in new[] { "partial", "empty", "headers", "cancel", "cancel-send", "cancel-audio", "dispose", "send-error", "audio-error", "sps", "pps", "race" })
    {
        // The fragmented writer derives durations from the format and allows overlapping input timestamps.
        if (fragmented && test is "send-error" or "audio-error") continue;
        string path = Path.Combine(directory.FullName, $"{test}-{fragmented}.mp4");
        using IStreamSession session = fragmented ? new FragmentedMp4Recording(path, true) : new Mp4Recording(path);
        await session.PublishAsync(format, default);
        if (test == "headers") Require(!await session.SendVideoAsync(new(headers, default), default), "Configuration counted as IDR.");
        else if (test != "empty") await session.SendVideoAsync(new(idr, TimeSpan.Zero), default);
        if (test is not ("empty" or "partial")) await session.SendAudioAsync(new(silence, TimeSpan.Zero), default);
        switch (test)
        {
            case "dispose": session.Dispose(); break;
            case "cancel": await Reject<OperationCanceledException>(() => session.CloseAsync(new(true))); break;
            case "cancel-send":
                await Reject<OperationCanceledException>(() => session.SendVideoAsync(new(delta, TimeSpan.FromSeconds(1)), new(true)));
                break;
            case "cancel-audio":
                await Reject<OperationCanceledException>(() => session.SendAudioAsync(new(silence, TimeSpan.FromSeconds(1)), new(true)));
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
        Require(session.Completion.IsCompleted, $"Recording left active after {test}.");
        session.Dispose();
        // Fragmented MP4 commits on a healthy Dispose and does not require an optional audio sample.
        bool saved = fragmented && test is "partial" or "dispose";
        Require(Saved(session) == saved && (test == "race" || File.Exists(path) == saved),
            $"Unexpected final state after {test} (fragmented={fragmented}).");
        Task closed = session.CloseAsync(default);
        if (test is "cancel" or "cancel-send" or "cancel-audio")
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

static void CheckFragmentBoxes(byte[] recording, int video)
{
    static void RejectBox(byte[] bytes)
    {
        using var input = new MemoryStream(bytes);
        try { _ = new Mp4VideoTrack(input); }
        catch (InvalidDataException) { return; }
        throw new IOException("Accepted an invalid MP4 box size.");
    }
    static byte[] Decode(byte[] bytes, bool unavailable)
    {
        using var input = new MemoryStream(bytes);
        var track = new Mp4VideoTrack(input);
        using var decoder = new TimestampDecoder();
        using var audio = new FileMediaAudioDecoder(new FileMediaAudioBuffer(), () => { });
        track.Decode(decoder, audio, default);
        Require(track.AudioUnavailable == unavailable && decoder.Times.Count == 1, "Incorrect MP4 track selection.");
        return decoder.LastPicture ?? throw new IOException("Missing fragmented MP4 picture.");
    }

    var picture = Decode(recording, false);
    byte[] padded = [.. recording.AsSpan(0, video + 100),
        0, 0, 0, 8, .. "free"u8, 0, 0, 0, 8, .. "skip"u8, .. recording.AsSpan(video + 100)];
    BinaryPrimitives.WriteInt32BigEndian(padded.AsSpan(video + 84), 124);
    Require(Decode(padded, false).SequenceEqual(picture), "Padding between moof and mdat shifted the sample.");

    // Extend the video moof by eight bytes and let the final mdat run to EOF.
    byte[] extended = [.. recording.AsSpan(0, video + 8), .. new byte[8], .. recording.AsSpan(video + 8)];
    BinaryPrimitives.WriteInt32BigEndian(extended.AsSpan(video), 1);
    BinaryPrimitives.WriteInt64BigEndian(extended.AsSpan(video + 8), 108);
    BinaryPrimitives.WriteInt32BigEndian(extended.AsSpan(video + 92), 116);
    BinaryPrimitives.WriteInt32BigEndian(extended.AsSpan(video + 108), 0);
    Require(Decode(extended, false).SequenceEqual(picture), "Extended moof shifted the sample offset.");
    RejectBox(extended[..(video + 15)]);
    foreach (long size in new[] { 15L, long.MaxValue })
    {
        BinaryPrimitives.WriteInt64BigEndian(extended.AsSpan(video + 8), size);
        RejectBox(extended);
    }

    byte[] damaged = recording.ToArray();
    int audioEntry = damaged.AsSpan().IndexOf("mp4a"u8);
    damaged[audioEntry] = (byte)'x';
    Require(Decode(damaged, true).SequenceEqual(picture), "Unsupported audio prevented video playback.");
    damaged[audioEntry] = recording[audioEntry];

    // The missing audio mdat must not consume the following video fragment,
    // even when the audio data offset now points into that fragment's mdat.
    int first = recording.AsSpan().IndexOf("moof"u8) - 4;
    byte[] missing = [.. recording.AsSpan(0, first + 100), .. recording.AsSpan(video)];
    BinaryPrimitives.WriteInt32BigEndian(missing.AsSpan(first + 84), 208);
    Require(Decode(missing, true).SequenceEqual(picture), "Missing audio data consumed a video fragment.");

    // Fail a payload read after the index was built. The next fragment remains readable.
    byte[] unreadable = [.. recording.AsSpan(0, first + 108), .. new byte[8192], .. recording.AsSpan(video)];
    BinaryPrimitives.WriteInt32BigEndian(unreadable.AsSpan(first + 92), 8192);
    BinaryPrimitives.WriteInt32BigEndian(unreadable.AsSpan(first + 100), 8200);
    using (var source = new MemoryStream(unreadable))
    using (var input = new CountingStream(source))
    using (var decoder = new TimestampDecoder())
    using (var audio = new FileMediaAudioDecoder(new FileMediaAudioBuffer(), () => { }))
    {
        var track = new Mp4VideoTrack(input);
        input.FailAt = first + 108;
        int errors = 0;
        track.Decode(decoder, audio, default, () => errors++);
        track.Decode(decoder, audio, default, () => errors++);
        Require(track.AudioUnavailable && errors == 1 && decoder.Times.Count == 2 &&
            picture.AsSpan().SequenceEqual(decoder.LastPicture), "AAC read failure interrupted video or repeated on loop.");
    }

    foreach (var (field, value) in new[] { (84, 0), (84, int.MaxValue), (92, 0), (92, int.MaxValue) })
    {
        var invalid = recording.ToArray();
        BinaryPrimitives.WriteInt32BigEndian(invalid.AsSpan(first + field), value);
        Require(Decode(invalid, true).SequenceEqual(picture), "Bad audio sample prevented video playback.");
        BinaryPrimitives.WriteInt32BigEndian(invalid.AsSpan(video + field), value);
        RejectBox(invalid);
    }

    // Reject a bad child size in video. The same error in an audio run only disables audio.
    int run = damaged.AsSpan().IndexOf("trun"u8) - 4;
    BinaryPrimitives.WriteInt32BigEndian(damaged.AsSpan(run), 7);
    Require(Decode(damaged, true).SequenceEqual(picture), "Malformed audio prevented video playback.");
    BinaryPrimitives.WriteInt32BigEndian(damaged.AsSpan(video + 68), 7);
    RejectBox(damaged);
    Console.WriteLine("PASS: extended moof, zero-sized mdat, malformed box bounds and audio fallback.");
}

static void CheckNalFraming(byte[] recording)
{
    // Retain the recorder's first fragment, replacing avcC and the single media sample.
    int avc = recording.AsSpan().IndexOf("avcC"u8) + 4;
    int configSize = BinaryPrimitives.ReadInt32BigEndian(recording.AsSpan(avc - 8)) - 8;
    int size = recording.AsSpan().IndexOf("trun"u8) + 20;
    int media = recording.AsSpan().IndexOf("mdat"u8) + 4;
    byte[] Decode(byte[] config, byte[] sample)
    {
        byte[] file = [.. recording.AsSpan(0, media), .. sample];
        BinaryPrimitives.WriteInt32BigEndian(file.AsSpan(avc - 8), config.Length + 8);
        config.CopyTo(file, avc);
        // Keep the avc1 entry the same size when substituting a shorter record.
        BinaryPrimitives.WriteInt32BigEndian(file.AsSpan(avc + config.Length), configSize - config.Length);
        "free"u8.CopyTo(file.AsSpan(avc + config.Length + 4));
        BinaryPrimitives.WriteInt32BigEndian(file.AsSpan(size), sample.Length);
        BinaryPrimitives.WriteInt32BigEndian(file.AsSpan(media - 8), sample.Length + 8);
        using var input = new MemoryStream(file);
        using var audio = new FileMediaAudioDecoder(new FileMediaAudioBuffer(), () => { });
        using var decoder = new TimestampDecoder();
        new Mp4VideoTrack(input).Decode(decoder, audio, default);
        return decoder.LastPicture ?? throw new IOException("Missing MP4 picture.");
    }
    void RejectNal(byte[] config, byte[] sample)
    {
        try { Decode(config, sample); }
        catch (InvalidDataException) { return; }
        throw new IOException("Accepted malformed MP4 NAL framing.");
    }

    byte[] config = [1, 66, 0, 30, 0xff, 0xe1, 0, 5, 0x67, 66, 0, 30, 1, 1, 0, 2, 0x68, 1];
    byte[] headers = [0, 0, 0, 1, 0x67, 66, 0, 30, 1, 0, 0, 0, 1, 0x68, 1];
    for (int width = 1; width <= 4; width++)
    {
        config[4] = (byte)(0xfc + width - 1);
        byte[] length = new byte[width];
        length[^1] = 2;
        var frame = Decode(config, [.. length, 9, 0x10, .. length, 0x65, 0x80]);
        Require(frame.SequenceEqual((byte[])[.. headers, 0, 0, 0, 1, 9, 0x10, 0, 0, 0, 1, 0x65, 0x80]),
            $"Incorrect MP4 Annex B bytes for {width}-byte lengths.");
        RejectNal(config, [.. length, 0x65]);
        RejectNal(config, [.. length, 0x65, 0x80, .. new byte[width]]);
        if (width > 1) RejectNal(config, [.. length, 0x65, 0x80, 0]);
    }
    RejectNal(config, [0xff, 0xff, 0xff, 0xff]);
    byte[] idr = [0, 0, 0, 2, 0x65, 0x80];
    RejectNal([0, .. config[1..]], idr);
    RejectNal([.. config[..6], 0, 0, 0], idr);
    RejectNal(config, []);
    for (int length = 0; length < config.Length; length++) RejectNal(config[..length], idr);
    Require(Decode([.. config[..5], 0xe0, 0], idr) is [0, 0, 0, 1, 0x65, 0x80] &&
        Decode([.. config[..6], 0, 1, 0x67, 0], idr) is [0, 0, 0, 1, 0x67, 0, 0, 0, 1, 0x65, 0x80],
        "MP4 must continue to pass in-band or short parameter sets to the decoder.");

    const int limit = 8 * 1024 * 1024;
    byte[] large = new byte[limit - headers.Length];
    large[4] = 0x65;
    BinaryPrimitives.WriteInt32BigEndian(large, large.Length - 4);
    Require(Decode(config, large).Length == limit, "Rejected the exact 8 MiB MP4 limit.");
    Array.Resize(ref large, large.Length + 1);
    BinaryPrimitives.WriteInt32BigEndian(large, large.Length - 4);
    RejectNal(config, large);
    Console.WriteLine("PASS: MP4 NAL widths, avcC and sample bounds, parameter sets and 8 MiB including start codes.");
}

sealed class TimestampDecoder : IVideoDecoder
{
    public List<TimeSpan> Times { get; } = [];
    public List<TimeSpan> DecodeTimes { get; } = [];
    public byte[]? FirstPicture { get; private set; }
    public byte[]? LastPicture { get; private set; }
    public void Push(ReadOnlySpan<byte> data, TimeSpan presentationTime, TimeSpan? decodeTime = null)
    {
        Times.Add(presentationTime);
        DecodeTimes.Add(decodeTime ?? TimeSpan.MinValue);
        LastPicture = data.ToArray();
        if (Times.Count == 1) FirstPicture = LastPicture;
    }
    public void Reset() { Times.Clear(); DecodeTimes.Clear(); }
    public void Drain() { }
    public void Dispose() { }
}
