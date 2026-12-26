using HaishinKit.Codecs;
using HaishinKit.Containers.MpegTs;
using HaishinKit.Playback;
using HaishinKit.Streaming;
using static SrtPlaybackFixture;

// Feed the same TS to the SRT receiver and file worker. The test decoder
// returns 120 frames per packet and separate mono PCM for the observer.
internal sealed class OpusPlaybackCheck : IStreamPlaybackObserver, IVideoDecoderFactory
{
    private static readonly AudioFactory Factory = new();
    private readonly List<(long Ticks, PlaybackPcmFormat Format, int Samples, short First)> buffers = [];
    private static byte[] Unit(byte id) => [0x7f, 0xe0, 2, 0x80, id];
    private readonly record struct Expected(int AtFrame, int Id, int StartTrim = 0, int EndTrim = 0);

    internal static async Task Run()
    {
        AudioCodecRegistry.Shared.Register(Factory);
        var packets = await RecordAudio((0, Unit(1)), (null, Unit(2)), (5, Unit(3)));
        var pmt = packets.Single(p => Pid(p) == 0x1000);
        var removed = pmt.ToArray();
        removed[3]++;
        removed[removed.AsSpan().IndexOf("Opus"u8)] = (byte)'X';
        var restored = pmt.ToArray();
        restored[3] += 2;
        int second = packets.FindIndex(p => Pid(p) == 0x101) + 1;
        Expected[] afterGap = [new(0, 1), new(240, 3)];
        await Check("PMT removal", [.. packets.Take(second), removed, restored, .. packets.Skip(second)], 2, afterGap);
        foreach (var packet in packets.Skip(second).Where(p => Pid(p) == 0x101)) packet[3]++;
        await Check("continuity gap", packets, 2, afterGap);

        var restart = await RecordAudio((4000, Unit(4)), (0, Unit(1)), (null, Unit(2)));
        await Check("timeline reset", restart, 2, [new(4 * 48000, 4), new(0, 1), new(120, 2)]);

        // The old Opus decoder is gone when AAC rolls back, but its PCM is still queued at zero.
        var switched = await RecordAudio((4000, Unit(4)), (4000, Unit(0)), (0, Unit(0)), (0, Unit(1)));
        var aac = (await Record(VideoStreamCodec.H264AnnexB, (0, [0, 0, 1, 0x65, 0x88])))
            .Chunk(188).Single(p => Pid(p) == 0x1000);
        aac[3]++;
        foreach (var packet in switched.Where(p => Pid(p) == 0x101).Skip(1).Take(2))
        {
            // Replace the five-byte AU with PES stuffing and a single ADTS sync byte.
            int pes = 5 + packet[4];
            packet[pes + 3] = 0xc0;
            packet[pes + 8] += 4;
            packet.AsSpan(^5).Fill(0xff);
        }
        switched.Insert(switched.FindLastIndex(p => Pid(p) == 0x101), restored);
        switched.Insert(switched.FindIndex(p => Pid(p) == 0x101) + 1, aac);
        await Check("timeline reset during AAC", switched, 2, [new(4 * 48000, 4), new(0, 1)]);
        await CheckReadAhead(Restart.AudioFirst);
        await CheckReadAhead(Restart.VideoFirst);
        await CheckReadAhead(Restart.OverLimit);
        await CheckReadAheadLimits();
        await CheckLongVideoLoss();

        // Two AUs in one PES. Apply start/end trim and skip an extension in
        // the first, then trim all of the second without losing its duration.
        byte[] combined = [0x7f, 0xfc, 2, 0, 1, 0, 2, 1, 42, 0x80, 1, 0x7f, 0xf0, 2, 0, 120, 0x80, 2];
        var clip = await RecordAudio((null, Unit(9)), (0, combined), (null, Unit(3)), (10, Unit(4)));
        await Check("trim and PTS", clip, 1, [new(0, 1, 1, 2), new(120, 2, 120), new(240, 3), new(480, 4)]);

        var malformed = await RecordAudio((0, [0x7f, 0xe4, 2, 0xff, 0x80, 1]));
        try
        {
            await Play(new OpusPlaybackCheck(), [.. malformed.SelectMany(p => p)]);
            throw new IOException("SRT accepted a truncated Opus extension.");
        }
        catch (InvalidDataException) { }
        Console.WriteLine("PASS: SRT and file Opus timing, trim, observer, continuity and timeline resets");
    }

    private static async Task Check(string reason, List<byte[]> packets, int sessions, Expected[] units)
    {
        var test = new OpusPlaybackCheck();
        byte[] ts = [.. packets.SelectMany(p => p)];
        int before = Factory.Disposed;
        await Play(test, ts);
        if (Factory.Disposed - before != sessions)
            throw new IOException($"SRT decoder lifetime after {reason}: {Factory.Disposed - before} sessions.");
        var expected = new List<(long, PlaybackPcmFormat, int, short)>();
        short[] pcm = new short[1200];
        // TransportStreamRecording adds one second to source timestamps.
        static long ObserverTicks(int frame) => TimeSpan.TicksPerSecond + frame * TimeSpan.TicksPerSecond / 48000;
        foreach (var (at, id, start, endTrim) in units)
        {
            expected.Add((ObserverTicks(at), new(48000, 1), 120, (short)id));
            int end = 120 - endTrim;
            if (start == end) continue;
            expected.Add((ObserverTicks(at + start), new(48000, 2), (end - start) * 2, (short)(id * 1000 + start)));
            // The file mixer reads the first 600 frames of the final timeline.
            if (at >= pcm.Length / 2) continue;
            for (int i = start; i < end; i++)
            {
                pcm[(at + i) * 2] = (short)(id * 1000 + i);
                pcm[(at + i) * 2 + 1] = (short)(-id * 1000 - i);
            }
        }
        if (!test.buffers.SequenceEqual(expected))
            throw new IOException($"SRT observer after {reason}: {string.Join(", ", test.buffers)}");

        string path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.ts");
        try
        {
            File.WriteAllBytes(path, ts);
            var codecs = new VideoCodecRegistry();
            codecs.Register(test);
            before = Factory.Disposed;
            await using var file = new FileMediaPlayer(path, loop: false, videoDecoders: codecs);
            await file.Completion.WaitAsync(TimeSpan.FromSeconds(5));
            var mixed = new short[pcm.Length];
            file.Audio.Mix(mixed, 100);
            if (file.Failed || file.AudioUnavailable || Factory.Disposed - before != sessions || !mixed.SequenceEqual(pcm))
                throw new IOException($"File Opus after {reason}: {Factory.Disposed - before} sessions, first sample {mixed[0]}.");
        }
        finally { File.Delete(path); }
    }

    private static Task Publish(TransportStreamRecording output)
    {
        byte[] head = [.. "OpusHead"u8, 1, 1, 0, 0, 0x80, 0xbb, 0, 0, 0, 0, 0];
        return output.PublishAsync(new(new(VideoStreamCodec.H264AnnexB, 16, 16, 25, default),
            new(AudioStreamCodec.Opus, 48000, 1, head)), default);
    }

    private static readonly byte[] Key = [0, 0, 1, 0x65, 0x88];
    private static readonly byte[] ConfiguredKey = [0, 0, 1, 0x67, 0x42, 0, 30, 0x80, 0, 0, 1, 0x68, 0xc0, .. Key];

    private enum Restart { AudioFirst, VideoFirst, OverLimit }

    private static async Task CheckReadAhead(Restart restart)
    {
        bool overLimit = restart == Restart.OverLimit;
        string path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.ts");
        try
        {
            using var output = new TransportStreamRecording(path);
            await Publish(output);
            Task AudioAt(int ms, byte id) => output.SendAudioAsync(new(new byte[] { 0x80, id }, TimeSpan.FromMilliseconds(ms)), default);
            Task VideoAt(int ms, byte[] data) => output.SendVideoAsync(new(data, TimeSpan.FromMilliseconds(ms)), default);
            byte[] delta = [0, 0, 1, 0x41, 0x88];
            await AudioAt(0, 9);
            await AudioAt(4000, 4);
            await VideoAt(4040, ConfiguredKey);
            if (restart == Restart.VideoFirst)
            {
                // The only IDR in the new segment is still pending when audio rewinds.
                await VideoAt(40, ConfiguredKey);
                await AudioAt(0, 1);
            }
            else
            {
                await VideoAt(4080, delta); // Completes the preceding unbounded video PES.
                await AudioAt(0, 1);
                await VideoAt(0, delta); // Must wait for an IDR after Reset.
                await VideoAt(40, Key); // Reuse the same track's SPS/PPS.
            }
            // The second segment alone fits exactly. The entire pass exceeds one hour.
            if (overLimit) await VideoAt(3_600_040, delta);
            await output.CloseAsync(default);

            var ready = new TaskCompletionSource<FileMediaPlayer>(TaskCreationOptions.RunContinuationsAsynchronously);
            var mixed = new List<short>();
            var test = new OpusPlaybackCheck();
            test.afterFrame = () =>
            {
                short[] pair = new short[2];
                ready.Task.GetAwaiter().GetResult().Audio.Mix(pair, 100);
                mixed.AddRange(pair);
            };
            var codecs = new VideoCodecRegistry();
            codecs.Register(test);
            await using var file = new FileMediaPlayer(path, loop: false, videoDecoders: codecs);
            ready.SetResult(file);
            await file.Completion.WaitAsync(TimeSpan.FromSeconds(5));
            if (file.Failed != overLimit || file.AudioUnavailable || file.CompletedLoops != (overLimit ? 0 : 1) || test.resets != 1 ||
                test.drains != 2 || !mixed.SequenceEqual(new short[] { 4000, -4000, 1000, -1000 }))
                throw new IOException($"File read-ahead {restart}: {test.drains} drains, {test.resets} resets, PCM [{string.Join(", ", mixed)}].");
            Console.WriteLine(overLimit ? "PASS: file duration limit spans Opus timestamp resets" :
                $"PASS: {restart} reset retains matching Opus PCM and resumes on a configured IDR");
        }
        finally { File.Delete(path); }
    }

    private static async Task CheckReadAheadLimits()
    {
        static TimeSpan Ms(int ms) => TimeSpan.FromMilliseconds(ms);
        var key = new StreamSample(Key, TimeSpan.Zero);
        await Check("499 ms PTS", 0, key, new(Key, Ms(499)));
        await Check("500 ms PTS", 1, key, new(Key, Ms(500)));
        // Both pictures have the same PTS. Only their decode times advance.
        var first = new StreamSample(Key, Ms(600), Ms(0));
        await Check("499 ms DTS", 0, first, new(Key, Ms(600), Ms(499)));
        await Check("500 ms DTS", 1, first, new(Key, Ms(600), Ms(500)));
        await Check("32 pictures", 0, Enumerable.Repeat(key, 32).ToArray());
        await Check("33 pictures", 1, Enumerable.Repeat(key, 33).ToArray());

        // Include an AUD so the writer leaves the access unit size unchanged.
        const int half = 4 * 1024 * 1024;
        byte[] large = new byte[half + 1];
        ReadOnlySpan<byte> header = [0, 0, 0, 1, 9, 0xf0, .. Key];
        header.CopyTo(large);
        var picture = new StreamSample(large.AsMemory(0, half), TimeSpan.Zero);
        await Check("8 MiB", 0, picture, picture);
        await Check("8 MiB + 1 byte", 1, picture, new(large, TimeSpan.Zero));
        // A short pooled picture has spare capacity. Only payload bytes count
        // towards the read-ahead limit, even with a full 8 MiB of pictures.
        var small = new StreamSample(large.AsMemory(0, 32769), TimeSpan.Zero);
        var rest = new StreamSample(large.AsMemory(0, half - small.Data.Length), TimeSpan.Zero);
        await Check("8 MiB with padding", 0, small, rest, picture);
        await Check("8 MiB + 1 byte with padding", 1, small, rest, new(large, TimeSpan.Zero));
        Console.WriteLine("PASS: file read-ahead respects PTS/DTS, picture count and byte limits");

        static async Task Check(string name, int expectedBeforeAudio, params StreamSample[] pictures)
        {
            string path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.ts");
            try
            {
                using var output = new TransportStreamRecording(path);
                await Publish(output);
                foreach (var sample in pictures) await output.SendVideoAsync(sample, default);
                // Starting another unbounded video PES delivers the last test picture.
                // The next audio PES marks the boundary without depending on wall time.
                var last = pictures[^1];
                await output.SendVideoAsync(new(Key, last.PresentationTime, last.DecodeTime), default);
                await output.SendAudioAsync(new(new byte[] { 0x80, 1 }, last.PresentationTime), default);
                await output.CloseAsync(default);

                int beforeAudio = 0, total = 0;
                var ready = new TaskCompletionSource<FileMediaPlayer>(TaskCreationOptions.RunContinuationsAsynchronously);
                var test = new OpusPlaybackCheck { emitOnPush = true };
                test.afterFrame = () =>
                {
                    total++;
                    if (!ready.Task.GetAwaiter().GetResult().Audio.Decoded) beforeAudio++;
                };
                var codecs = new VideoCodecRegistry();
                codecs.Register(test);
                await using var file = new FileMediaPlayer(path, loop: false, videoDecoders: codecs);
                ready.SetResult(file);
                await file.Completion.WaitAsync(TimeSpan.FromSeconds(5));
                if (file.Failed || file.AudioUnavailable || !file.Audio.Decoded || beforeAudio != expectedBeforeAudio ||
                    total != pictures.Length + 1 || test.drains != 1 || test.resets != 0)
                    throw new IOException($"File read-ahead {name}: {beforeAudio} pictures before audio, {total} total.");
            }
            finally { File.Delete(path); }
        }
    }

    private static async Task CheckLongVideoLoss()
    {
        string path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.ts");
        try
        {
            using var output = new TransportStreamRecording(path);
            await Publish(output);
            // Nine seconds of 2.5 ms Opus packets exceed the eight-second PCM buffer.
            // Only the first picture, at 40 ms, will survive the continuity gap.
            byte[] delta = [0, 0, 1, 0x41, 0x88];
            for (int i = 0; i < 3600; ++i)
            {
                var time = TimeSpan.FromTicks(i * 25_000L);
                // Mark the final 400 ms so a premature loop cannot pass as continuous audio.
                byte id = (byte)(i == 0 ? 1 : i >= 3440 ? 3 : 2);
                await output.SendAudioAsync(new(new byte[] { 0x80, id }, time), default);
                if (i > 0 && i % 16 == 0)
                    await output.SendVideoAsync(new(i == 16 ? ConfiguredKey : delta, time), default);
            }
            await output.CloseAsync(default);
            var packets = File.ReadAllBytes(path).Chunk(188).ToList();
            packets.Remove(packets.Where(p => Pid(p) == 0x100).ElementAt(2));
            File.WriteAllBytes(path, [.. packets.SelectMany(p => p)]);

            await Task.WhenAll(Play(immediate: true, loop: true), Play(immediate: false, loop: false));
            Console.WriteLine("PASS: long AVC loss preserves Opus PCM through the loop boundary and delayed output");
        }
        finally { File.Delete(path); }

        async Task Play(bool immediate, bool loop)
        {
            var presented = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var replayed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int frames = 0;
            var test = new OpusPlaybackCheck { emitOnPush = immediate };
            test.afterFrame = () =>
            {
                if (++frames == 1) presented.TrySetResult();
                else replayed.TrySetResult();
            };
            var codecs = new VideoCodecRegistry();
            codecs.Register(test);
            await using var file = new FileMediaPlayer(path, loop, codecs);
            await presented.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // The mixer reads on its own clock, after the decoder callback returns.
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var pcm = new short[960];
            for (int block = 0; block < (loop ? 870 : 10); ++block)
            {
                // Use absolute deadlines so timer jitter does not accumulate across the loop.
                int wait = 100 + block * 10 - (int)clock.ElapsedMilliseconds;
                if (wait > 0) await Task.Delay(wait);
                Array.Clear(pcm);
                file.Audio.Mix(pcm, 100);
                for (int i = 0; i < pcm.Length / 2; ++i)
                {
                    int expected = (block == 0 && i < 120 ? 1000 : block >= 860 ? 3000 : 2000) + i % 120;
                    if (pcm[2 * i] != expected || pcm[2 * i + 1] != -expected)
                        throw new IOException($"Long AVC loss, immediate={immediate}: missing PCM at block {block}, sample {i}.");
                }
            }
            if (loop)
            {
                await replayed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                if (file.Failed || file.AudioUnavailable || file.CompletedLoops != 1 || test.resets != 1)
                    throw new IOException("Playback did not restart after the gap.");
                return;
            }
            await file.Completion.WaitAsync(TimeSpan.FromSeconds(15));
            if (file.Failed || file.AudioUnavailable || file.CompletedLoops != 1 || frames != 1 || test.drains != 1 || test.resets != 0)
                throw new IOException($"Long AVC loss, immediate={immediate}: {frames} frames, {test.drains} drains, {test.resets} resets.");
        }
    }

    private static async Task<List<byte[]>> RecordAudio(params (int? Ms, byte[] Payload)[] units)
    {
        string path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.ts");
        try
        {
            using var output = new TransportStreamRecording(path);
            await Publish(output);
            foreach (var (ms, payload) in units)
                await output.SendAudioAsync(new(new byte[payload.Length - 3], TimeSpan.FromMilliseconds(ms ?? 0)), default);
            await output.SendVideoAsync(new(new byte[] { 0, 0, 1, 0x65, 0x88 }, TimeSpan.FromMilliseconds(40)), default);
            await output.CloseAsync(default);
            var packets = File.ReadAllBytes(path).Chunk(188).ToList();
            int index = 0;
            foreach (var packet in packets.Where(p => Pid(p) == 0x101))
            {
                var (ms, payload) = units[index++];
                // Small audio PES packets fit one TS packet, padded before the PES.
                payload.CopyTo(packet.AsSpan(188 - payload.Length));
                if (ms == null)
                {
                    int pes = 5 + packet[4];
                    packet[pes + 7] = 0;
                    packet.AsSpan(pes + 9, 5).Fill(0xff);
                }
            }
            return packets;
        }
        finally { File.Delete(path); }
    }

    public void OnDecoderAudioBuffer(TimeSpan time, ReadOnlySpan<short> samples, PlaybackPcmFormat format) =>
        buffers.Add((time.Ticks, format, samples.Length, samples[0]));
    public void OnAudioBuffer(TimeSpan time, ReadOnlySpan<short> samples, int rate, int channels) =>
        buffers.Add((time.Ticks, new(rate, channels), samples.Length, samples[0]));
    public void OnVideoFrame(TimeSpan time) { }
    public string Identifier => "file-test";
    public IReadOnlyCollection<VideoStreamCodec> Codecs => [VideoStreamCodec.H264AnnexB];
    public bool IsAvailable(VideoStreamCodec codec) => true;
    private Action? afterFrame;
    private bool emitOnPush;
    private int drains, resets;
    public IVideoDecoder Create(VideoStreamCodec codec, VideoDecoderOutput output) => new Video(this, output);
    private sealed class Video(OpusPlaybackCheck owner, VideoDecoderOutput output) : IVideoDecoder
    {
        private readonly Queue<TimeSpan> pending = new();
        public void Push(ReadOnlySpan<byte> data, TimeSpan pts, TimeSpan? dts = null)
        {
            if (owner.resets != 0 && pending.Count == 0 && !data.EndsWith(ConfiguredKey))
                throw new IOException("Missing configured IDR after reset.");
            pending.Enqueue(pts);
            if (owner.emitOnPush) Present();
        }
        public void Reset() { pending.Clear(); owner.resets++; }
        public void Drain()
        {
            owner.drains++;
            Present();
        }
        private void Present()
        {
            while (pending.TryDequeue(out var pts))
            {
                output(new(new byte[384], 16, 16), pts, TimeSpan.Zero);
                owner.afterFrame?.Invoke();
            }
        }
        public void Dispose() { }
    }

    private sealed class AudioFactory : IAudioDecoderFactory
    {
        public int Disposed;
        public string Identifier => "opus-test";
        public IReadOnlyCollection<AudioStreamCodec> Codecs => [AudioStreamCodec.Opus];
        public bool IsAvailable(AudioStreamCodec codec) => true;
        public IAudioDecoder Create(AudioStreamCodec codec) => new Audio(this);
    }

    private sealed class Audio(AudioFactory owner) : IAudioDecoder
    {
        public int SampleRate => 48000;
        public int PlaybackChannels => 2;
        public short[] Decode(ReadOnlySpan<byte> packet, out ReadOnlySpan<short> coded, out int channels)
        {
            if (packet.Length != 2 || packet[0] != 0x80) throw new IOException("Incorrect Opus AU boundaries.");
            channels = 1;
            coded = Enumerable.Repeat((short)packet[1], 120).ToArray();
            short[] pcm = new short[240];
            for (int i = 0; i < 120; i++)
            {
                pcm[2 * i] = (short)(packet[1] * 1000 + i);
                pcm[2 * i + 1] = (short)-pcm[2 * i];
            }
            return pcm;
        }
        public void Reset() => throw new IOException("Expected fresh Opus history.");
        public void Dispose() => owner.Disposed++;
    }
}
