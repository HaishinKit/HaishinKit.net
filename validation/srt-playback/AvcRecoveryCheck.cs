using HaishinKit.Codecs;
using HaishinKit.Playback;
using HaishinKit.Streaming;
using static SrtPlaybackFixture;

internal sealed class AvcRecoveryCheck(Action? onReset = null, Action? onDispose = null, bool file = false) : IVideoDecoderFactory
{
    private const VideoStreamCodec Avc = VideoStreamCodec.H264AnnexB, Hevc = VideoStreamCodec.HevcAnnexB;
    private static readonly byte[] Aud = [0, 0, 0, 1, 9, 0xf0];
    private static readonly byte[] Sps = [0, 0, 1, 0x67, 0x42, 0, 30, 0x80];
    private static readonly byte[] Pps = [0, 0, 0, 1, 0x68, 0xc0];
    private static readonly byte[] Key = [0, 0, 1, 0x65, 0x88];
    private static readonly byte[] Delta = [0, 0, 1, 0x41, 0x88];
    private static readonly byte[] First = [.. Sps, .. Pps, .. Key];
    private readonly List<Decoder> decoders = [];

    internal static async Task Run()
    {
        // A normal start must still reach a custom decoder without an SDK keyframe gate.
        var normal = new AvcRecoveryCheck();
        await Play(normal, await Record(Avc, (0, Key), (40, Delta)));
        if (normal.decoders is not [{ Pushes: 2, Resets: 0, Drains: 1, Disposed: true }])
            throw new IOException("Changed uninterrupted AVC playback.");

        var initial = (await Record(Avc, (0, First), (40, Delta), (80, Key), (120, First))).Chunk(188).ToArray();
        initial.First(p => Pid(p) == SelectedPid)[1] |= 0x80; // Damaged first picture.
        var start = new AvcRecoveryCheck();
        await Play(start, [.. initial.SelectMany(p => p)]);
        if (start.decoders is not [{ Pushes: 1, Resets: 1, ResetBeforeFirstPush: true, Drains: 1 }])
            throw new IOException("Initial AVC packet loss did not wait for a configured IDR.");

        // Drop a PES. An unbounded PES immediately before the gap is discarded too.
        byte[] gap = await Gap(Key);
        foreach (var input in new[]
        {
            gap,
            await Gap([.. Sps, .. Key]),
            await Gap([.. Pps, .. Key]),
            await Gap(First),
        })
        {
            var loss = new AvcRecoveryCheck();
            await Play(loss, input);
            if (loss.decoders is not [{ Pushes: 2, Resets: 1, Drains: 1, Disposed: true } decoder] ||
                !decoder.Last.SequenceEqual(Aud.Concat(First)) ||
                decoder.Pts != TimeSpan.FromMilliseconds(160) || decoder.Dts != TimeSpan.FromMilliseconds(150))
                throw new IOException("Lost AVC headers, PTS or DTS on recovery.");
        }

        var padded = new AvcRecoveryCheck();
        byte[] valid = [.. Sps, 0, 0, .. Pps, 0, 0, .. Key, 0, 0];
        await Play(padded, await Gap(valid));
        if (padded.decoders is not [{ Pushes: 2, Resets: 1 } recovered] ||
            !recovered.Last.SequenceEqual(Aud.Concat(valid)))
            throw new IOException("Changed an AVC recovery picture containing trailing zeros.");

        foreach (byte[] incomplete in new byte[][]
        {
            Delta, [0, 0, 1, 0x67, 1, .. Key], [0, 0, 1, 0x68, .. Key],
            [0, 0, 1, 0x65], [0, 0, 1, 0x65, .. Aud],
            // Annex B trailing zeros can follow an empty IDR or pad a short parameter set.
            [0, 0, 1, 0x65, 0], [0, 0, 1, 0x65, 0, .. Aud],
            [0, 0, 1, 0x67, 0x42, 0, 30, 0, 0, .. Key], [0, 0, 1, 0x68, 0, 0, .. Key]
        })
        {
            var tail = new AvcRecoveryCheck();
            await Play(tail, await Gap(incomplete));
            if (tail.decoders is not [{ Pushes: 1, Drains: 0, Disposed: true }])
                throw new IOException($"Resumed AVC without a configured IDR for {Convert.ToHexString(incomplete)}.");
        }

        // Replace the AUD inserted by the TS writer with a slice missing its start code.
        byte[] garbage = await Gap(Key);
        int aud = garbage.AsSpan().LastIndexOf(Aud);
        if (aud < 0) throw new IOException("Missing AVC access unit delimiter.");
        garbage[aud] = 0x41;
        var unframed = new AvcRecoveryCheck();
        await Play(unframed, garbage);
        if (unframed.decoders is not [{ Pushes: 1, Resets: 0, Drains: 0 }])
            throw new IOException("Recovered on a later IDR after unframed data.");

        var framing = new AvcRecoveryCheck();
        await Play(framing, await Gap([0, 0, 1, .. Key], [.. Key, 0, 0, 0, 1, .. Key],
            [.. Key, 0, 0, 1], [.. Key, 0, 0, 1, 0], [.. Key, 0, 0, 1, 0x67],
            [.. Key, 0, 0, 1, 0x68], Delta, Key));
        if (framing.decoders is not [{ Pushes: 2, Resets: 1, Drains: 1 } intact] ||
            !intact.Last.SequenceEqual(Aud.Concat(First)) ||
            intact.Pts != TimeSpan.FromMilliseconds(440) || intact.Dts != TimeSpan.FromMilliseconds(430))
            throw new IOException("AVC reset on an empty NAL or a parameter set following a slice.");

        var timeline = new AvcRecoveryCheck();
        await Play(timeline, await Record(Avc, (4000, First), (0, Delta), (40, Key)));
        if (timeline.decoders is not [{ Pushes: 2, Resets: 1, Drains: 1 } resumed] ||
            !resumed.Last.SequenceEqual(Aud.Concat(First)) || resumed.Pts != TimeSpan.FromMilliseconds(40))
            throw new IOException("AVC did not recover on the new timeline.");

        var original = await Record(Avc, (0, First), (40, Delta));
        byte[] nextSps = [.. Sps.AsSpan(0, Sps.Length - 1), 0x90];
        byte[] nextPps = [0, 0, 1, 0x68, 0xd0];
        var damaged = new AvcRecoveryCheck();
        await Play(damaged, await Gap([0, 0, 1, 0xe5, 0x80], [.. Key, 0, 0, 1, 0x65, 0],
            [0, 0, 1, 0xe7, 66, 0, 30, 1, .. nextPps, .. Key], Key,
            [.. nextSps, 0, 0, 1, 0x68, .. nextPps, .. Key], Delta, Key));
        if (damaged.decoders is not [{ Pushes: 2, Resets: 1, Drains: 1 } repaired] ||
            !repaired.Last.SequenceEqual(Aud.Concat(nextSps).Concat(nextPps).Concat(Key)) ||
            repaired.Pts != TimeSpan.FromMilliseconds(400) || repaired.Dts != TimeSpan.FromMilliseconds(390))
            throw new IOException("Resumed AVC on damaged data or lost the valid replacement SPS/PPS.");

        var next = WithoutTimestamps(await Record(Avc, (160, Key), (180, nextSps), (200, Key),
            (210, nextPps), (220, Delta), (240, Key)), 1);
        var untimed = new AvcRecoveryCheck();
        await Play(untimed, WithoutTimestamps(await Record(Avc, (0, First), (40, nextSps), (80, Key)), 1));
        if (untimed.decoders is not [{ Pushes: 2, Resets: 0 } updated] ||
            !updated.Last.SequenceEqual(Aud.Concat(nextSps).Concat(Pps).Concat(Key)))
            throw new IOException("Lost untimed AVC configuration during normal playback.");

        byte[] hevcKey = [0, 0, 1, 0x40, 1, 1, 0, 0, 1, 0x42, 1, 2, 0, 0, 1, 0x44, 1, 3, 0, 0, 1, 0x26, 1, 4];
        var other = await Record(Hevc, (80, hevcKey), (120, hevcKey));
        byte[] changedPid = [.. original, .. Switch(next, 1, movePid: true)];
        byte[] changedCodec = [.. original, .. Switch(other, 1), .. Switch(next, 2)];
        // PID removal and restoration without a PES in between changes the
        // generation even though the next video PES has no discontinuity flag.
        var removed = original.Chunk(188).Single(p => Pid(p) == 0x1000);
        removed[3]++;
        int stream = removed.AsSpan().IndexOf((byte[])[0x1b, 0xe1, SelectedPid & 255, 0xf0, 7]);
        if (stream < 0) throw new IOException("Missing selected video in PMT.");
        removed[stream] = 0;
        byte[] restoredPid = [.. original, .. removed, .. Switch(next, 2)];
        foreach (var input in new[] { changedPid, restoredPid, changedCodec })
        {
            var change = new AvcRecoveryCheck();
            await Play(change, input);
            if (change.decoders.Count != (input == changedCodec ? 3 : 2) ||
                change.decoders.Any(d => d.Pushes != 1 || d.Resets != 0 || !d.Disposed) ||
                change.decoders.SkipLast(1).Any(d => d.Drains != 0) ||
                change.decoders[^1] is not { Codec: Avc, Drains: 1 } last ||
                !last.Last.SequenceEqual(Aud.Concat(nextSps).Concat(nextPps).Concat(Key)) ||
                last.Pts != TimeSpan.FromMilliseconds(240) || last.Dts != TimeSpan.FromMilliseconds(230))
                throw new IOException("AVC track switch reused prior headers or failed to collect split SPS/PPS.");
        }

        foreach (bool reset in new[] { true, false })
        {
            using var stop = new CancellationTokenSource();
            var cancel = reset ? new AvcRecoveryCheck(onReset: stop.Cancel) : new AvcRecoveryCheck(onDispose: stop.Cancel);
            try { await Play(cancel, reset ? gap : changedPid, stop.Token); throw new IOException("Ignored cancellation."); }
            catch (OperationCanceledException error) when (error.CancellationToken == stop.Token) { }
            if (cancel.decoders is not [{ Pushes: 1, Drains: 0, Disposed: true }])
                throw new IOException("Cancelled AVC recovery leaked or started a decoder.");
        }
        Console.WriteLine("PASS: SRT AVC loss, reset, PID and codec changes, split headers, PTS/DTS, EOF and cancellation.");
        await CheckFiles([.. initial.SelectMany(p => p)], gap, changedPid, restoredPid, [.. nextSps, .. nextPps, .. Key]);
    }

    private static async Task CheckFiles(byte[] initialLoss, byte[] gap, byte[] changedPid, byte[] restoredPid, byte[] newKey)
    {
        // All of these fit inside the file look-ahead. A decoder that only
        // emits on drain exposes a premature reset or a misplaced track switch.
        var normal = await PlayFile(await Record(Avc, (0, Key), (40, Delta), (80, Key)));
        if (normal is not [{ Events: ["push 0", "push 40", "push 80", "drain", "dispose"] }])
            throw new IOException("Changed uninterrupted file input or gated a custom decoder on SPS/PPS.");

        var initial = await PlayFile(initialLoss);
        if (initial is not [{ Events: ["reset", "push 80", "drain", "dispose"] }])
            throw new IOException("File did not wait for a configured IDR after losing its first picture.");

        var loss = await PlayFile(gap);
        if (loss is not [{ Events: ["push 0", "drain", "reset", "push 160", "drain", "dispose"] } resumed] ||
            !resumed.Last.SequenceEqual(Aud.Concat(First)) || resumed.Dts != TimeSpan.FromMilliseconds(150))
            throw new IOException("File lost queued pictures, cached AVC headers or DTS across a gap.");

        var damaged = await PlayFile(await Gap([.. Key, .. Delta], [0, 0, 1, 0x68, .. Key], Key));
        if (damaged is not [{ Events: ["push 0", "drain", "dispose"] }])
            throw new IOException("File resumed on a mixed picture or reused an invalidated PPS at EOF.");

        var timeline = await PlayFile(await Record(Avc, (4000, First), (0, Delta), (40, Key)));
        if (timeline is not [{ Events: ["push 0", "drain", "reset", "push 40", "drain", "dispose"] }])
            throw new IOException("File did not wait for an IDR on a rewound video timeline.");

        foreach (var input in new[] { changedPid, restoredPid })
        {
            var change = await PlayFile(input);
            if (change is not [{ Events: ["push 0", "drain", "dispose"] } old,
                { Events: ["push 240", "drain", "dispose"] } next] ||
                !old.Last.SequenceEqual(Aud.Concat(First)) || !next.Last.SequenceEqual(Aud.Concat(newKey)) ||
                next.Dts != TimeSpan.FromMilliseconds(230))
                throw new IOException("File crossed PIDs or lost the split, untimed AVC parameters.");
        }

        foreach (var stop in new[] { FileStop.Reset, FileStop.Dispose })
        {
            var stopped = await PlayFile(stop == FileStop.Reset ? gap : changedPid, stop);
            if (stopped is not [{ Pushes: 1, Drains: 1, Disposed: true }])
                throw new IOException("File cancellation during restart leaked or started a decoder.");
        }
        Console.WriteLine("PASS: file AVC read-ahead, loss, IDR, timeline, PID, split headers, PTS/DTS, EOF and cancellation.");
    }

    private enum FileStop { None, Reset, Dispose }

    private static async Task<List<Decoder>> PlayFile(byte[] clip, FileStop stop = FileStop.None)
    {
        // Hide the primary video in the PMT so file playback selects the same
        // AVC PID (including its DTS and any packet loss) as the SRT test.
        var bytes = clip.ToArray();
        for (int offset = 0; offset < bytes.Length; offset += 188)
        {
            var packet = bytes.AsSpan(offset, 188);
            if ((packet[1] & 31) != 0x10 || packet[2] != 0) continue;
            int entry = packet.IndexOf((byte[])[0x1b, 0xe1, 0, 0xf0, 7]);
            if (entry < 0) throw new IOException("Missing primary video in PMT.");
            packet[entry] = 0;
        }

        string path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.ts");
        try
        {
            File.WriteAllBytes(path, bytes);
            var ready = new TaskCompletionSource<FileMediaPlayer>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Stop() => ready.Task.GetAwaiter().GetResult().Dispose();
            var test = new AvcRecoveryCheck(stop == FileStop.Reset ? Stop : null, stop == FileStop.Dispose ? Stop : null, file: true);
            var registry = new VideoCodecRegistry();
            registry.Register(test);
            await using var player = new FileMediaPlayer(path, loop: false, videoDecoders: registry);
            ready.SetResult(player);
            await player.Completion.WaitAsync(TimeSpan.FromSeconds(5));
            bool stopped = stop != FileStop.None;
            if (player.Failed || player.CompletedLoops != (stopped ? 0 : 1) || (player.Latest == null) != stopped)
                throw new IOException("Unexpected file completion during AVC recovery.");
            return test.decoders;
        }
        finally { File.Delete(path); }
    }

    private static async Task<byte[]> Gap(byte[] candidate, params byte[][] following)
    {
        var packets = (await Record(Avc, [(0, First), (40, Delta), (80, Delta), (120, Delta), (160, candidate),
            .. following.Select((data, i) => (200 + i * 40, data))])).Chunk(188).ToList();
        packets.Remove(packets.Where(p => Pid(p) == SelectedPid).ElementAt(2));
        return [.. packets.SelectMany(p => p)];
    }

    public string Identifier => "avc-recovery";
    public IReadOnlyCollection<VideoStreamCodec> Codecs => [Avc, Hevc];
    public bool IsAvailable(VideoStreamCodec codec) => true;
    public IVideoDecoder Create(VideoStreamCodec codec, VideoDecoderOutput output)
    {
        if (decoders.Count > 0 && !decoders[^1].Disposed) throw new IOException("Old decoder still open.");
        var decoder = new Decoder(codec, onReset, onDispose, file ? output : null);
        decoders.Add(decoder);
        return decoder;
    }

    private sealed class Decoder(VideoStreamCodec codec, Action? onReset, Action? onDispose, VideoDecoderOutput? output) : IVideoDecoder
    {
        internal readonly List<string> Events = [];
        internal VideoStreamCodec Codec => codec;
        internal int Pushes, Resets, Drains;
        internal bool ResetBeforeFirstPush, Disposed;
        internal byte[] Last = [];
        internal TimeSpan Pts;
        internal TimeSpan? Dts;
        public void Push(ReadOnlySpan<byte> data, TimeSpan pts, TimeSpan? dts = null)
        {
            ObjectDisposedException.ThrowIf(Disposed, this);
            Events.Add($"push {pts.TotalMilliseconds}");
            Pushes++;
            Last = data.ToArray();
            Pts = pts;
            Dts = dts;
        }
        public void Reset()
        {
            Events.Add("reset");
            Resets++;
            ResetBeforeFirstPush = Pushes == 0;
            onReset?.Invoke();
        }
        public void Drain()
        {
            Events.Add("drain");
            Drains++;
            output?.Invoke(new(new byte[384], 16, 16), Pts, TimeSpan.Zero);
        }
        public void Dispose()
        {
            ObjectDisposedException.ThrowIf(Disposed, this);
            Events.Add("dispose");
            Disposed = true;
            onDispose?.Invoke();
        }
    }
}
