using System.Buffers.Binary;
using HaishinKit.Codecs;
using HaishinKit.Streaming;
using static SrtPlaybackFixture;

// Run the SRT receive path on real TS packets without a socket or a native HEVC decoder.
internal sealed class HevcDrainCheck(Action? onDrain = null, Action? onDispose = null, Action? onReplacementPush = null)
    : IVideoDecoderFactory, IStreamPlaybackObserver
{
    private static readonly byte[] Key = [0, 0, 0, 1, 0x26, 1, 11];
    private static readonly byte[] Delta = [0, 0, 0, 1, 0x02, 1, 12];
    private static readonly byte[] Vps = [0, 0, 0, 1, 0x40, 1, 1];
    private static readonly byte[] Pps = [0, 0, 0, 1, 0x44, 1, 1];
    private static byte[] Sps(byte value) => [0, 0, 0, 1, 0x42, 1, value];
    private static byte[] Headers(byte sps) => [.. Vps, .. Sps(sps), .. Pps];

    private readonly List<int> frames = [];
    private readonly List<Delayed> decoders = [];

    internal static async Task Run()
    {
        byte[] first = [.. Headers(1), .. Key];
        byte[] repeat = [.. Headers(1), .. Delta];
        byte[] next = [.. Headers(2), .. Key];
        await CheckUntimed(first, next);
        foreach (bool separate in new[] { false, true })
        {
            byte[] stream = separate
                ? await Record((0, first), (40, repeat), (80, Sps(2)), (120, Delta), (160, Key))
                : await Record((0, first), (40, repeat), (160, next));
            var test = new HevcDrainCheck();
            await test.Play(stream);
            if (test.frames is not [1000, 1040, 1160] ||
                test.decoders is not [{ Pushes: 2, Drains: 1, Disposed: true }, { Pushes: 1, Drains: 1, Disposed: true }])
                throw new IOException($"Unexpected HEVC replacement output: {string.Join(", ", test.frames)} ms.");
            var replacement = test.decoders[1];
            if (!replacement.Data.SequenceEqual(next) || replacement.Dts != TimeSpan.FromMilliseconds(150))
                throw new IOException("Missing HEVC configuration or incorrect DTS after replacement.");
        }

        // Remove a single-packet PES. The next timestamped picture must not flush the old decoder.
        var packets = (await Record((0, first), (40, Delta), (80, Delta), (120, next))).Chunk(188).ToList();
        var selected = packets.Where(packet => Pid(packet) == SelectedPid).ToArray();
        packets.Remove(selected[2]);
        var lost = new HevcDrainCheck();
        await lost.Play([.. packets.SelectMany(packet => packet)]);
        if (lost.frames is not [1120] || lost.decoders is not [{ Drains: 0, Disposed: true }, { Drains: 1, Disposed: true }])
            throw new IOException("A continuity gap drained the previous HEVC decoder.");

        // The untimed final PES must still report the gap, without submitting its picture.
        var truncated = new HevcDrainCheck();
        await truncated.Play(WithoutTimestamps([.. packets.SelectMany(packet => packet)], 2));
        if (truncated.frames.Count != 0 || truncated.decoders is not [{ Drains: 0, Disposed: true }])
            throw new IOException("A continuity gap at EOF drained the previous HEVC decoder.");

        // No subsequent continuity counter can report a damaged final continuation packet.
        byte[] picture = [.. next, .. new byte[200]];
        var streamEnd = await Record((0, first), (40, picture));
        foreach (int track in new[] { 0, (int)Track })
        {
            var damaged = streamEnd.Chunk(188).ToArray();
            var tail = damaged.Last(p => Pid(p) == 0x100 + 2 * track);
            if ((tail[1] & 0x40) != 0) throw new IOException("Expected a continuation packet.");
            tail[1] |= 0x80;
            await CheckEnd([.. damaged.SelectMany(p => p)], damagedVideo: track == Track);
        }

        await CheckEnd(streamEnd[..^1], damagedVideo: true);
        var partial = streamEnd[^188..^1];
        await CheckEnd([.. streamEnd, .. partial], damagedVideo: false); // duplicate
        partial[2] = 0; // PID 0x100, the other video track
        partial[3]++;
        await CheckEnd([.. streamEnd, .. partial], damagedVideo: false);

        // With a declared PES length even a completely missing final packet is detectable.
        int pes = streamEnd.Length - 2 * 188 + 4;
        if (!streamEnd.AsSpan(pes, 3).SequenceEqual(new byte[] { 0, 0, 1 }))
            throw new IOException("Expected a two-packet video PES without leading adaptation.");
        BinaryPrimitives.WriteUInt16BigEndian(streamEnd.AsSpan(pes + 4), (ushort)(3 + streamEnd[pes + 8] + picture.Length));
        await CheckEnd(streamEnd, damagedVideo: false);
        await CheckEnd(streamEnd[..^188], damagedVideo: true);

        var reset = new HevcDrainCheck();
        await reset.Play(await Record((4000, first), (0, next)));
        if (reset.frames is not [1000] || reset.decoders is not [{ Drains: 0, Disposed: true }, { Drains: 1, Disposed: true }])
            throw new IOException("A timeline reset drained the previous HEVC decoder.");

        var change = await Record((0, first), (40, next));
        var failure = new IOException("synthetic drain failure");
        var failing = new HevcDrainCheck(() => throw failure);
        try { await failing.Play(change); throw new IOException("Lost drain failure."); }
        catch (IOException error) when (error == failure) { }
        if (failing.decoders is not [{ Drains: 1, Disposed: true }])
            throw new IOException("A failed drain leaked the decoder or started a replacement.");

        // The decoder cancels before emitting its pending frame, on a parameter change or at EOF.
        foreach (var stream in new[] { change, WithoutTimestamps(change, 1), await Record((0, first)) })
        {
            using var stop = new CancellationTokenSource();
            var cancelled = new HevcDrainCheck(stop.Cancel);
            try { await cancelled.Play(stream, stop.Token); throw new IOException("Ignored cancellation during drain."); }
            catch (OperationCanceledException error) when (error.CancellationToken == stop.Token) { }
            if (cancelled.frames.Count != 0 || cancelled.decoders is not [{ Drains: 1, Disposed: true }])
                throw new IOException("A cancelled drain emitted a frame, leaked the decoder or started a replacement.");
        }
        foreach (bool duringRelease in new[] { true, false })
        {
            using var stop = new CancellationTokenSource();
            var cancelled = duringRelease ? new HevcDrainCheck(onDispose: stop.Cancel)
                : new HevcDrainCheck(onReplacementPush: stop.Cancel);
            try { await cancelled.Play(change, stop.Token); throw new IOException("Ignored cancellation during replacement."); }
            catch (OperationCanceledException error) when (error.CancellationToken == stop.Token) { }
            if (cancelled.frames is not [1000] || cancelled.decoders.Count != (duringRelease ? 1 : 2) ||
                cancelled.decoders.Any(d => !d.Disposed))
                throw new IOException("A cancelled replacement emitted a new frame or left an unexpected decoder.");
        }
        Console.WriteLine("PASS: SRT HEVC untimed headers, replacement, IRAP, PTS/DTS, loss, track changes, reset, drain failure and cancellation.");
    }

    private static async Task CheckUntimed(byte[] first, byte[] next)
    {
        var startup = new HevcDrainCheck();
        await startup.Play(WithoutTimestamps(await Record((0, Headers(1)), (40, Key), (80, Delta)), 0));
        if (startup.frames is not [1040, 1080] || startup.decoders is not [{ Pushes: 2, Drains: 1, Disposed: true }])
            throw new IOException("Lost HEVC startup parameters in a PES without timestamps.");

        byte[] sps = Sps(2);
        byte[] aud = [0, 0, 1, 0x46, 1, 0x50];
        foreach (byte[] repeated in new byte[][]
        {
            [], Vps, sps, Pps, [.. Vps, .. sps], [.. Vps, .. Pps], [.. sps, .. Pps], Headers(2)
        })
        {
            var split = WithoutTimestamps(await Record((0, Vps), (40, sps), (80, [.. Pps, .. Key]), (120, Delta),
                (160, [.. aud, .. repeated, .. Key])), 0, 1, 2);
            var partial = new HevcDrainCheck();
            await partial.Play(split);
            if (partial.frames is not [1160] || partial.decoders is not [{ Pushes: 1, Drains: 1 } resumed] ||
                !resumed.Data.SequenceEqual(aud.Concat(next)) || resumed.Dts != TimeSpan.FromMilliseconds(30))
                throw new IOException($"Unexpected HEVC recovery with repeated headers {Convert.ToHexString(repeated)}.");
        }

        // A different start code or trailing zero padding does not change the SPS.
        var change = new HevcDrainCheck();
        await change.Play(WithoutTimestamps(await Record((0, first), (40, [0, 0, 1, 0x42, 1, 1, 0, 0]),
            (80, Delta), (120, sps), (160, [.. sps, .. Key]), (200, Delta), (240, Key)), 1, 3, 4));
        if (change.frames is not [1000, 1080, 1240] ||
            change.decoders is not [{ Pushes: 2, Drains: 1, Disposed: true }, { Pushes: 1, Drains: 1, Disposed: true } replacement] ||
            !replacement.Data.SequenceEqual(next) || replacement.Dts != TimeSpan.FromMilliseconds(230))
            throw new IOException("Unexpected HEVC drain, picture or timestamp on an untimed change.");

        var end = new HevcDrainCheck();
        await end.Play(WithoutTimestamps(await Record((0, first), (40, sps), (80, Key)), 1, 2));
        if (end.frames is not [1000] || end.decoders is not [{ Pushes: 1, Drains: 1, Disposed: true }])
            throw new IOException("Untimed HEVC pictures started a replacement at EOF.");

        foreach (byte[] incomplete in new byte[][]
        {
            [.. Headers(1), 0, 0, 1, 0x26, 1], [.. Headers(1), 0, 0, 1, 0x26, 1, .. aud],
            [.. Headers(1), 0, 0, 1, 0x26, 1, 0, 0, .. aud], [.. Headers(1), 0, 0, 1, 0x26, 0, 11],
            [.. Headers(1), 0, 0, 1, 0x26, 1, 0, 0], [.. Vps, 0, 0, 1, 0x42, 1, 0, 0, .. Pps, .. Key],
            [.. Vps, .. sps, .. Key, .. Pps]
        })
        {
            var invalid = new HevcDrainCheck();
            await invalid.Play(await Record((0, incomplete)));
            if (invalid.decoders.Count != 0)
                throw new IOException($"Accepted incomplete HEVC recovery data {Convert.ToHexString(incomplete)}.");
        }

        // Reject a parameter exceeding the cache limit, but allow a large picture.
        var limited = new HevcDrainCheck();
        byte[] oversized = [.. sps, .. new byte[65536 - sps.Length], 2];
        byte[] largeKey = [.. Key, .. new byte[65536], 2];
        await limited.Play(WithoutTimestamps(await Record((0, first), (40, oversized), (80, Key),
            (120, sps), (160, largeKey)), 1, 3));
        if (limited.frames is not [1160] ||
            limited.decoders is not [{ Drains: 0, Disposed: true }, { Pushes: 1, Drains: 1 } recovered] ||
            !recovered.Data.SequenceEqual(Headers(2).Concat(largeKey)))
            throw new IOException("HEVC accepted an oversized SPS or rejected a valid large picture.");

        // A bad VPS must not hide the oversized SPS or the new PPS later in the same PES.
        byte[] newPps = [0, 0, 0, 1, 0x44, 1, 2];
        byte[] mixed = [.. Vps[..6], .. oversized, .. newPps];
        var damaged = new HevcDrainCheck();
        await damaged.Play(WithoutTimestamps(await Record((0, first), (40, mixed), (80, [.. Vps, .. Key]),
            (120, sps), (160, Key)), 1, 3));
        if (damaged.frames is not [1160] ||
            damaged.decoders is not [{ Drains: 0, Disposed: true }, { Pushes: 1, Drains: 1 } repaired] ||
            !repaired.Data.SequenceEqual((byte[])[.. Vps, .. sps, .. newPps, .. Key]))
            throw new IOException("HEVC reused stale parameter sets after a damaged multi-set PES.");

        // A correction in the same PES can help the next picture, never the damaged one.
        var corrected = new HevcDrainCheck();
        await corrected.Play(await Record((0, first), (40, [.. Vps[..6], .. next]), (80, Key)));
        if (corrected.frames is not [1080] ||
            corrected.decoders is not [{ Drains: 0, Disposed: true }, { Pushes: 1, Drains: 1 } freshSets] ||
            !freshSets.Data.SequenceEqual(next))
            throw new IOException("HEVC failed to isolate a damaged picture from its corrected headers.");

        var gap = WithoutTimestamps(await Record((0, first), (40, Delta), (80, Delta), (120, sps), (160, Key)), 3)
            .Chunk(188).ToList();
        gap.Remove(gap.Where(p => Pid(p) == SelectedPid).ElementAt(2));
        var lost = new HevcDrainCheck();
        await lost.Play([.. gap.SelectMany(p => p)]);
        if (lost.frames is not [1160] || lost.decoders is not [{ Drains: 0, Disposed: true }, { Drains: 1 } fresh] ||
            !fresh.Data.SequenceEqual(next))
            throw new IOException("Lost HEVC parameters or drained the old decoder after a continuity gap.");

        var reset = new HevcDrainCheck();
        await reset.Play(WithoutTimestamps(await Record((4000, first), (0, Key), (20, Headers(2)), (40, Key)), 2));
        if (reset.frames is not [1040] || reset.decoders is not [{ Drains: 0, Disposed: true }, { Pushes: 1, Drains: 1 }])
            throw new IOException("HEVC reused old headers or missed untimed headers after a clock reset.");

        var original = await Record((0, first), (40, Delta));
        var other = await SrtPlaybackFixture.Record(VideoStreamCodec.H264AnnexB, (80, [0, 0, 1, 0x65, 0x88]));
        var switched = WithoutTimestamps(await Record((160, sps), (180, Key), (200, Vps), (220, Key),
            (240, Pps), (260, Key)), 0, 2, 4);
        foreach (byte[] input in new byte[][]
        {
            [.. original, .. Switch(switched, 1, movePid: true)],
            [.. original, .. Switch(other, 1), .. Switch(switched, 2)]
        })
        {
            var track = new HevcDrainCheck();
            await track.Play(input);
            if (track.frames is not [1260] || track.decoders is not [{ Drains: 0, Disposed: true }, { Pushes: 1, Drains: 1 } last] ||
                !last.Data.SequenceEqual(next) || last.Dts != TimeSpan.FromMilliseconds(250))
                throw new IOException("HEVC track switch reused stale headers or lost split untimed parameters.");
        }
    }

    private static async Task CheckEnd(byte[] packets, bool damagedVideo)
    {
        var receiver = new HevcDrainCheck();
        await receiver.Play(packets);
        if (damagedVideo
            ? receiver.frames.Count != 0 || receiver.decoders is not [{ Drains: 0, Disposed: true }]
            : receiver.frames is not [1000, 1040])
            throw new IOException($"Unexpected HEVC output at EOF (damaged video: {damagedVideo}): {string.Join(", ", receiver.frames)}.");
    }

    private static Task<byte[]> Record(params (int Milliseconds, byte[] Data)[] samples) =>
        SrtPlaybackFixture.Record(VideoStreamCodec.HevcAnnexB, samples);

    private Task Play(byte[] packets, CancellationToken token = default) =>
        SrtPlaybackFixture.Play(this, packets, token);

    public string Identifier => "delayed";
    public IReadOnlyCollection<VideoStreamCodec> Codecs => [VideoStreamCodec.HevcAnnexB];
    public bool IsAvailable(VideoStreamCodec codec) => true;
    public IVideoDecoder Create(VideoStreamCodec codec, VideoDecoderOutput output)
    {
        if (decoders.Count > 0 && !decoders[^1].Disposed)
            throw new IOException("Replacement started before the old decoder was released.");
        var decoder = new Delayed(output, onDrain, onDispose, decoders.Count == 0 ? null : onReplacementPush);
        decoders.Add(decoder);
        return decoder;
    }
    public void OnVideoFrame(TimeSpan time) => frames.Add((int)time.TotalMilliseconds);
    public void OnAudioBuffer(TimeSpan time, ReadOnlySpan<short> samples, int rate, int channels) { }

    private sealed class Delayed(VideoDecoderOutput output, Action? onDrain, Action? onDispose, Action? onPush) : IVideoDecoder
    {
        public int Pushes, Drains;
        public bool Disposed;
        public byte[] Data = [];
        public TimeSpan? Dts;
        private TimeSpan? pending;
        public void Push(ReadOnlySpan<byte> data, TimeSpan pts, TimeSpan? dts = null)
        {
            Emit();
            Pushes++;
            Data = data.ToArray();
            Dts = dts;
            pending = pts;
            if (onPush != null) { onPush(); Emit(); }
        }
        private void Emit()
        {
            ObjectDisposedException.ThrowIf(Disposed, this);
            if (pending is { } time) output(new(new byte[6], 2, 2), time, TimeSpan.FromMilliseconds(40));
            pending = null;
        }
        public void Drain()
        {
            Drains++;
            onDrain?.Invoke();
            Emit();
        }
        public void Reset() => throw new NotSupportedException();
        public void Dispose()
        {
            ObjectDisposedException.ThrowIf(Disposed, this);
            Disposed = true;
            onDispose?.Invoke();
        }
    }
}
