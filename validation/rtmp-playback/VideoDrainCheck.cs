using System.Reflection;
using HaishinKit.Codecs;
using HaishinKit.Mixer.Screens;
using HaishinKit.Mixer.Video;
using HaishinKit.Streaming;

// Feed complete legacy and Enhanced RTMP tags without native video or audio codecs.
internal sealed class VideoDrainCheck : IVideoDecoderFactory, IStreamPlaybackObserver
{
    private enum Route { Avc, Avc1, HevcSdr, HevcHlg, Av1Sdr, Av1Hlg, Vp8, Vp9 }
    private enum Change
    {
        Continuous, Reset, EarlyAudio, ShortTail, AudioGap, AudioLimit, ResetWithOffset, FractionalReset, Wrap, SequenceEnd, Eof,
        Invalid, InBand, SplitSets, PartialSets, IncompleteSets, Cancel, Release, Failure
    }
    private readonly Route route;
    private readonly VideoStreamCodec codec;
    private readonly bool hevc, annexB, enhanced, hlg;
    private readonly List<Delayed> decoders = [];
    private readonly List<TimeSpan> frames = [];
    private int audioCallbacks;
    private Action? onDrain;
    private Action? onRelease;

    private VideoDrainCheck(Route route)
    {
        this.route = route;
        codec = route switch
        {
            Route.Avc or Route.Avc1 => VideoStreamCodec.H264AnnexB,
            Route.HevcSdr or Route.HevcHlg => VideoStreamCodec.HevcAnnexB,
            Route.Av1Sdr or Route.Av1Hlg => VideoStreamCodec.Av1,
            Route.Vp8 => VideoStreamCodec.Vp8,
            _ => VideoStreamCodec.Vp9
        };
        hevc = codec == VideoStreamCodec.HevcAnnexB;
        annexB = hevc || codec == VideoStreamCodec.H264AnnexB;
        enhanced = route != Route.Avc;
        hlg = route is Route.HevcHlg or Route.Av1Hlg;
    }

    internal static void Run(string option)
    {
        Route[] routes = option switch
        {
            "--hevc-drain" => [Route.HevcSdr, Route.HevcHlg],
            "--avc-drain" => [Route.Avc, Route.Avc1],
            _ => [Route.Av1Sdr, Route.Av1Hlg, Route.Vp8, Route.Vp9]
        };
        foreach (var route in routes)
        foreach (var change in Enum.GetValues<Change>())
        {
            if (change == Change.FractionalReset && route == Route.Avc) continue;
            var test = new VideoDrainCheck(route);
            if (!test.annexB && change == Change.ResetWithOffset) continue;
            if (!test.hevc && change is Change.InBand or Change.SplitSets or Change.PartialSets or Change.IncompleteSets) continue;
            test.Check(change);
        }
        string formats = string.Join(", ", routes);
        Console.WriteLine($"PASS: {formats} changes, bounded early PCM, playback continuity, DTS reset/wrap, drain and cancellation.");
    }

    internal static byte[] HevcRecord(byte marker, int lengthSize, bool inBand = false)
    {
        byte[] record = new byte[23];
        record[0] = record[16] = 1;
        record[1] = record[17] = record[18] = 2;
        record[21] = (byte)(lengthSize - 1);
        if (inBand) return record;
        record[22] = 3;
        return [.. record, 0xa0, 0, 1, 0, 3, 0x40, 1, marker,
            0xa1, 0, 1, 0, 3, 0x42, 1, marker, 0xa2, 0, 1, 0, 3, 0x44, 1, marker];
    }

    private void Check(Change change)
    {
        const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        var registry = new VideoCodecRegistry { HlgDecoder = hlg ? this : null };
        if (!hlg) registry.Register(this);
        var type = typeof(VideoCodec).Assembly.GetType("HaishinKit.Playback.DecodedMediaPlayback", true)!;
        var playback = Activator.CreateInstance(type, [48000, 2, new FixedTime()])!;
        type.GetProperty("Observer", Hidden)!.SetValue(playback, this);
        var add = type.GetMethod("AddAudio")!.CreateDelegate<Action<TimeSpan, short[]>>(playback);
        var read = type.GetMethod("ReadAudio")!.CreateDelegate<Func<long, int, bool, ScreenAudioFrame?>>(playback);

        using var stop = new CancellationTokenSource();
        using var receiver = VideoCancellationCheck.CreateRtmp(playback, registry, hlg);
        var decoder = receiver.GetType();
        decoder.GetProperty("Cancellation", Hidden)!.SetValue(receiver, stop.Token);
        var decode = decoder.GetMethod("Decode", Hidden)!.CreateDelegate<Action<byte, uint, Span<byte>>>(receiver);
        var drain = decoder.GetMethod("Drain", Hidden)!.CreateDelegate<Action<CancellationToken>>(receiver);
        byte[] fourCc = codec switch
        {
            VideoStreamCodec.HevcAnnexB => "hvc1"u8.ToArray(),
            VideoStreamCodec.Av1 => "av01"u8.ToArray(),
            VideoStreamCodec.Vp8 => "vp08"u8.ToArray(),
            VideoStreamCodec.Vp9 => "vp09"u8.ToArray(),
            _ => "avc1"u8.ToArray()
        };
        void Header(byte[] record) => decode(9, 0, enhanced
            ? [0x90, .. fourCc, .. record] : [0x17, 0, 0, 0, 0, .. record]);
        void Picture(uint stamp, bool key, byte[] data, int offset = 0) => decode(9, stamp, !annexB
            ? [(byte)(key ? 0x91 : 0xa1), .. fourCc, .. data] : enhanced
            ? [(byte)(key ? 0x91 : 0xa1), .. fourCc, (byte)(offset >> 16), (byte)(offset >> 8), (byte)offset, .. data]
            : [(byte)(key ? 0x17 : 0x27), 1, (byte)(offset >> 16), (byte)(offset >> 8), (byte)offset, .. data]);
        void Require(bool condition, string message)
        {
            if (!condition) throw new IOException($"{route} {change}: {message}");
        }

        uint start = change switch
        {
            Change.Wrap => uint.MaxValue - 499,
            Change.ShortTail or Change.ResetWithOffset => 0,
            Change.AudioGap => 1000,
            Change.EarlyAudio when enhanced => 1000, // Both timelines fit in the retention window.
            _ => 4000
        };
        byte[] Record(byte marker) => codec switch
        {
            VideoStreamCodec.Av1 => [0x81, 0, hlg ? (byte)0x4c : (byte)0x0c, 0, 0x0a, 1, marker],
            VideoStreamCodec.Vp8 or VideoStreamCodec.Vp9 => [0, marker, 0x82, 2, 2, 6, 0, 0],
            VideoStreamCodec.HevcAnnexB => HevcRecord(marker, marker == 2 ? 2 : 4,
                marker == 2 && change is Change.InBand or Change.SplitSets),
            _ => [1, 66, 0, 30, marker == 2 ? (byte)0xfd : (byte)0xff, 0xe1, 0, 5, 0x67, 66, 0, 30, marker, 1, 0, 2, 0x68, marker]
        };
        byte[] first = Record(1);
        byte[] second = Record(2);
        // The outgoing VP8 decoder still has a full-range picture when the limited-range header arrives.
        if (codec == VideoStreamCodec.Vp8 && change == Change.Continuous) first[2] |= 1;
        if (codec == VideoStreamCodec.Av1 && change == Change.Reset) second = second[..4];
        if (change == Change.PartialSets) second = [.. second[..22], 1, .. second[23..31]]; // VPS only
        if (change == Change.IncompleteSets)
        {
            second[^8] = 0x22; // More PPS units may follow in-band.
            second[^1] = 1;
        }
        byte[] key = codec switch
        {
            VideoStreamCodec.HevcAnnexB => [0, 3, 0x26, 1, 0x80],
            VideoStreamCodec.H264AnnexB => [0, 1, 0x65],
            VideoStreamCodec.Av1 => [0x32, 1, 0x80],
            _ => [0x80, 0, 1]
        };
        byte[] inter = codec switch
        {
            VideoStreamCodec.HevcAnnexB => [0, 3, 2, 1, 0x80],
            VideoStreamCodec.H264AnnexB => [0, 1, 0x41],
            VideoStreamCodec.Av1 => [0x32, 1, 0x81],
            _ => [0x81, 0, 1]
        };
        byte[] Initial(byte[] frame) => annexB ? [0, 0, .. frame] : frame;
        byte[] sei = hevc ? [0, 3, 0x4e, 1, 0x80] : [0, 2, 6, 0x80];
        Header(first);
        if (change == Change.Invalid && route == Route.Avc)
        {
            // The file player's 8 MiB access-unit limit does not apply to RTMP.
            byte[] large = new byte[8 * 1024 * 1024 + 4];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(large, large.Length - 4);
            large[4] = 0x65;
            Picture(start, true, large);
            Require(decoders[0].Data.Length > large.Length, "Lost the AVC parameter sets on a large picture.");
        }
        else Picture(start, true, Initial(key));
        if (codec == VideoStreamCodec.Av1)
            Require(decoders[0].Data.SequenceEqual(first[4..].Concat(key)), "Missing initial configOBUs.");
        Header(first);
        Header([]);
        if (change == Change.Invalid)
        {
            byte[][] invalid = codec == VideoStreamCodec.Av1 ? [first[..3], [0x01, 0, 0, 0]] :
                !annexB ? [first[..3], [.. second[..^1], 1]] : hevc ?
                [second[..22], second[..24], second[..27], second[..^1], [.. second, 0],
                 [.. second[..27], 0, .. second[28..]], [.. second[..28], 0x42, .. second[29..]],
                 [.. second[..36], 0xc2, .. second[37..]], [.. second[..^2], 0, 2],
                 [.. second[..^3], 0x26, 1, 0x80], [.. second[..^4], 2, 0x44, 1]] :
                [second[..9], second[..^1], [.. second[..13], 0],
                [.. second[..7], 1, 0x67, .. second[13..]], [.. second[..7], 4, .. second[8..12], .. second[13..]],
                [.. second[..15], 1, 0x68],
                [.. second[..5], 0xe0, 0], [.. second[..8], 0x68, .. second[9..]], [.. second[..^2], 0x65, 1]];
            foreach (byte[] bad in invalid)
            {
                try { Header(bad); throw new IOException("Accepted an invalid video configuration."); }
                catch (InvalidDataException) { }
            }
            if (annexB)
            {
                foreach (byte[] bad in new byte[][]
                {
                    [0, 0, 0], [0, 0, 0, 0], [0, 0, 0, 2, 1], [0xff, 0xff, 0xff, 0xff],
                    [.. Initial(key), 0]
                })
                {
                    try { Picture(start + 100, false, bad); throw new IOException("Accepted an invalid NAL length."); }
                    catch (InvalidDataException) { }
                }
            }
            if (codec == VideoStreamCodec.Vp8)
            {
                try { Header([.. first[..5], 9, 0, 0]); throw new IOException("Accepted an unsupported VP8 matrix."); }
                catch (NotSupportedException) { }
            }
            byte[] different = hevc ? "av01"u8.ToArray() : "hvc1"u8.ToArray();
            try { decode(9, 0, [0x90, .. different, 0x81, 0, 0, 0]); throw new IOException("Accepted a codec switch."); }
            catch (NotSupportedException) { }
            if (enhanced && annexB)
            {
                try { decode(9, 0, [0x91, .. fourCc, 0, 0]); throw new IOException("Accepted a partial composition offset."); }
                catch (InvalidDataException) { }
            }
        }
        void ModifiedPicture(int nanos, bool key, byte[] data) =>
            decode(9, start + 400, [(byte)(key ? 0x97 : 0xa7), 2, (byte)(nanos >> 16), (byte)(nanos >> 8),
                (byte)nanos, 3, .. fourCc, .. data]);
        // The two wire offsets differ by 1 ns, below the resolution of TimeSpan.
        if (change == Change.FractionalReset)
            ModifiedPicture(900_099, false, Initial(inter));
        else if (change == Change.ResetWithOffset)
            Picture(440, false, Initial(inter));
        else
            Picture(start + 400, false, Initial(inter));
        Require(decoders is [{ Pushes: 2, Disposed: false, Drains: 0 }], "Interrupted by a repeated or invalid header.");
        Require(annexB || decoders[0].Data.SequenceEqual(inter), "Changed a coded frame after startup.");
        if ((annexB || codec == VideoStreamCodec.Av1) && change is Change.Reset or Change.Continuous)
        {
            // Supplementary information can carry a placeholder or unrelated timestamp.
            Picture(change == Change.Reset ? 0 : start + 1000, false, annexB ? [0, 0, .. sei] : [0x2a, 1, 0x80]);
            Require(decoders[0].MetadataReceived, "The active decoder did not receive SEI or metadata.");
        }

        // A running PCM clock must keep its sample position through a continuous video update.
        short[] pcm = new short[48000 * 2];
        pcm[0] = 17;
        pcm[960] = 23;
        add(TimeSpan.Zero, pcm);
        Require(read(0, 480, false)?.Samples.Span[0] == 17, "Missing initial audio.");
        if (change is Change.ShortTail or Change.ResetWithOffset) add(TimeSpan.FromMilliseconds(440), new short[1920]);
        Header(Record(3)); // Superseded before the next picture.
        if (codec == VideoStreamCodec.Av1)
            Picture(0, true, [0x0a, 1, 3]); // These OBUs must be superseded too.
        void EarlyBlock(int i)
        {
            short[] block = new short[1920];
            block[0] = (short)(100 + i);
            add(TimeSpan.FromMilliseconds(i * 20 - (long)start), block);
        }
        if (change == Change.AudioLimit)
        {
            // Only the last 192 of these 20 ms blocks fit the 3.84 second window.
            for (int i = 0; i < 194; i++) EarlyBlock(i);
        }
        else if (change == Change.ResetWithOffset)
        {
            // The restarted picture is decoded at 400 ms but presented at 460 ms.
            for (int i = 23; i < 38; i++) EarlyBlock(i);
        }
        else if (change == Change.ShortTail)
        {
            for (int i = 0; i < 15; i++) EarlyBlock(i);
            // 161 ms after the new PCM, within rounding tolerance of the outgoing block's end.
            add(TimeSpan.FromMilliseconds(461), new short[1920]);
        }
        else if (change == Change.AudioGap)
        {
            for (int i = 0; i < 15; i++) EarlyBlock(i);
            EarlyBlock(34); // A 380 ms gap wholly on the new clock.
            EarlyBlock(50); // A 300 ms gap back to the outgoing audio timestamp.
        }
        else if (change is Change.EarlyAudio or Change.Continuous)
        {
            // Outgoing audio packets can arrive among PCM on a possibly restarted clock.
            // The live queue rejects the earlier timestamps until a picture confirms the reset.
            add(TimeSpan.FromMilliseconds(420), new short[1920]);
            for (int i = 0; i < 15; i++)
            {
                if (i == 5) add(TimeSpan.FromMilliseconds(440), new short[1920]);
                EarlyBlock(i);
            }
            // The last audio before the keyframe can still belong to the outgoing clock.
            if (change == Change.EarlyAudio) add(TimeSpan.FromMilliseconds(460), new short[1920]);
            Require(audioCallbacks == (change == Change.EarlyAudio ? 19 : 18), "Delayed PCM notification while waiting for a keyframe.");
        }
        Header(second);
        Header(second);
        Picture(start + 440, false, inter);
        if (hevc)
        {
            decode(9, 0, [0x93, .. fourCc]);
            // VPS/SPS/PPS, AUD and suffix SEI. None of these is a VCL NAL unit.
            Picture(0, true, [0, 3, 0x40, 1, 1, 0, 3, 0x42, 1, 1, 0, 3, 0x44, 1, 1, 0, 3, 0x46, 1, 1, 0, 3, 0x50, 1, 1]);
            if (change is Change.SplitSets or Change.PartialSets or Change.IncompleteSets)
            {
                // Separate parameter tags can precede the picture without a useful DTS.
                decode(9, 0, [0x93, .. fourCc, 0, 3, 0x44, 1, 2]);
                Picture(0, true, [0, 3, 0x42, 1, 2]);
                Header(second);
                if (change == Change.SplitSets) Picture(0, true, [0, 3, 0x40, 1, 2]);
                try { Picture(0, true, [0, 3, 0x42, 1, 3, 0, 4, 0x44]); throw new IOException("Accepted a partial parameter tag."); }
                catch (InvalidDataException) { }
            }
            foreach (byte[] bad in new byte[][] { [], [0, 1, 0x26], [0, 2, 0x26, 1], [0, 3, 0xa6, 1, 1],
                [0, 3, 0x26, 0, 1], [.. key, 0, 3, 0x26, 0, 1] })
            {
                try { Picture(0, true, bad); throw new IOException("Accepted an invalid HEVC frame."); }
                catch (InvalidDataException) { }
            }
        }
        else Picture(0, true, []);
        if (annexB)
        {
            Picture(0, true, sei); // A keyframe flag alone does not make SEI a picture.
            try { Picture(0, true, key[..^1]); throw new IOException("Accepted a partial NAL unit."); }
            catch (InvalidDataException) { }
        }
        byte[] prefix = [];
        if (codec == VideoStreamCodec.Av1 && change == Change.Invalid)
        {
            foreach (byte[] bad in new byte[][] { [0x0a], [0x0a, 2, 1], [0x7a, 0x80, 0x80, 4, .. new byte[65536]] })
            {
                try { Picture(0, true, bad); throw new IOException("Accepted truncated or oversized AV1 prefix data."); }
                catch (InvalidDataException) { }
            }
        }
        if (codec == VideoStreamCodec.Av1 && change is Change.Reset or Change.Continuous)
        {
            byte[] sequence = change == Change.Reset ? [0x0a, 1, 2] : [];
            byte[] metadata = [0x2e, 0, 1, 0x80];
            Picture(0, true, [0x12, 0, .. sequence]);
            Header(second); // Repeating the configuration must not lose a split sequence.
            Picture(0, true, metadata);
            prefix = [0x12, 0, .. sequence, .. metadata];
        }
        Require(decoders is [{ Pushes: 2, Drains: 0, Disposed: false }], "Used the header to infer a timeline reset.");
        if (change is Change.Eof or Change.SequenceEnd)
        {
            if (change == Change.SequenceEnd)
                decode(9, 0, enhanced ? [0x92, .. fourCc] : [0x17, 2, 0, 0, 0]);
            drain(stop.Token);
            Require(decoders is [{ Drains: 1 }] && frames.Count == 2, "Lost or duplicated the old tail at end of input.");
            return;
        }

        var error = new IOException("Synthetic drain failure.");
        if (change == Change.Cancel) onDrain = stop.Cancel;
        if (change == Change.Release) onRelease = stop.Cancel;
        if (change == Change.Failure) onDrain = () => throw error;
        uint next = change switch
        {
            Change.Reset or Change.EarlyAudio or Change.ShortTail or Change.AudioGap or Change.AudioLimit => 0,
            Change.ResetWithOffset => 400,
            Change.FractionalReset => start + 400,
            _ => unchecked(start + 600)
        };
        bool reset = next == 0 || change is Change.FractionalReset or Change.ResetWithOffset;
        int composition = change == Change.ResetWithOffset ? 60 : reset || !annexB ? 0 : -10;
        try
        {
            if (change == Change.FractionalReset)
                ModifiedPicture(900_098, true, key);
            else if (change == Change.InBand)
                Picture(next, true, [0, 3, 0x40, 1, 2, 0, 3, 0x42, 1, 2, 0, 3, 0x44, 1, 2, .. key], -10);
            else
                Picture(next, true, key, composition);
            Require(change is not (Change.Cancel or Change.Release or Change.Failure), "Lost a drain failure or cancellation.");
        }
        catch (OperationCanceledException e) when (change is Change.Cancel or Change.Release && e.CancellationToken == stop.Token) { }
        catch (IOException e) when (change == Change.Failure && e == error) { }
        if (change is Change.Cancel or Change.Release or Change.Failure)
        {
            Require(decoders is [{ Drains: 1, Disposed: true }] && frames.Count == (change == Change.Release ? 2 : 1),
                "Stopped replacement leaked a picture or decoder.");
            return;
        }

        drain(stop.Token);
        Require(decoders is [{ Disposed: true }, { Pushes: 1, Drains: 1 }] && decoders[0].Drains == (reset ? 0 : 1),
            "Incorrect decoder ownership or drain count.");
        byte[] expected = codec == VideoStreamCodec.Av1 ? [.. second[4..], .. prefix, .. key] : !annexB ? key : hevc
            ? [0, 0, 0, 1, 0x40, 1, 2, 0, 0, 0, 1, 0x42, 1, 2, 0, 0, 0, 1, 0x44, 1, 2, 0, 0, 0, 1, 0x26, 1, 0x80]
            : [0, 0, 0, 1, 0x67, 66, 0, 30, 2, 0, 0, 0, 1, 0x68, 2, 0, 0, 0, 1, 0x65];
        if (change == Change.IncompleteSets)
            expected = [.. expected[..14], 0, 0, 0, 1, 0x44, 1, 1, .. expected[14..]];
        Require(decoders[1].Data.SequenceEqual(expected), "Incorrect access unit after replacement.");
        if (!annexB) Require(decoders[1].Dts is null, "Introduced a decoder DTS for AV1/VPx.");
        var firstTime = TimeSpan.FromMilliseconds(start);
        if (reset)
        {
            object queue = type.GetField("video", Hidden)!.GetValue(playback)!;
            object? firstEntry = queue.GetType().GetProperty("First")!.GetValue(queue);
            Require((int)queue.GetType().GetProperty("Count")!.GetValue(queue)! == 1 &&
                firstEntry?.GetType().GetProperty("Value")!.GetValue(firstEntry) is ScreenFrame { Width: 4 },
                "Old or missing picture in the playback queue after a reset.");
            var restarted = TimeSpan.FromMilliseconds(next + composition);
            if (change == Change.FractionalReset) restarted += TimeSpan.FromTicks(900_098 / 100);
            Require(frames.SequenceEqual([firstTime, restarted]), "A reset drained old pictures or changed the PTS.");
            if (change == Change.AudioLimit)
                Require(read(0, 960, false)?.Samples.Span[0] == 102 && audioCallbacks == 195, "Incorrect PCM retention limit.");
            else if (change == Change.ResetWithOffset)
            {
                Require(decoders[1].Dts == TimeSpan.Zero && audioCallbacks == 17, "Incorrect restart clock or duplicate PCM.");
                for (int i = 0; i < 15; i++)
                    Require(read(i * 960, 960, false)?.Samples.Span[0] == 123 + i, $"Lost PCM at the picture PTS, block {i}.");
            }
            else if (change == Change.AudioGap)
            {
                var restored = read(0, 51 * 960, false);
                Require(restored is { } output && output.Samples.Span[34 * 1920] == 134 &&
                    output.Samples.Span[50 * 1920] == 150, "Lost valid restart audio after a gap.");
            }
            else if (change is Change.EarlyAudio or Change.ShortTail)
            {
                Require(audioCallbacks == (change == Change.ShortTail ? 18 : 19), "Replayed PCM notifications on reset.");
                short[] nextBlock = new short[1920];
                nextBlock[0] = 115;
                add(TimeSpan.FromMilliseconds(300), nextBlock);
                for (int i = 0; i < 16; i++)
                    Require(read(i * 960, 960, false)?.Samples.Span[0] == 100 + i, $"Missing restart block {i}.");
            }
            else Require(read(480, 480, false) is null, "A reset retained old audio.");
            return;
        }
        if (change == Change.Continuous) Require(audioCallbacks == 18, "Repeated a PCM notification.");
        if (codec == VideoStreamCodec.Vp8 && change == Change.Continuous)
        {
            var queue = type.GetField("video", Hidden)!.GetValue(playback)!;
            foreach (byte expectedY in new byte[] { 16, 16, 0 })
            {
                var entry = queue.GetType().GetProperty("First")!.GetValue(queue);
                var frame = (ScreenFrame?)entry?.GetType().GetProperty("Value")!.GetValue(entry);
                Require(frame?.Pixels.Span[0] == expectedY, "Applied the wrong vpcC range to a delayed VP8 picture.");
                queue.GetType().GetMethod("RemoveFirst")!.Invoke(queue, null);
            }
        }
        Require(frames.SequenceEqual([firstTime, firstTime + TimeSpan.FromMilliseconds(400),
                firstTime + TimeSpan.FromMilliseconds(600 + composition)]) &&
            (!annexB || decoders[1].Dts == TimeSpan.FromMilliseconds(600)), "Wrong PTS/DTS across a parameter change.");
        Require(read(480, 480, false)?.Samples.Span[0] == 23, "The PCM queue or clock was reset.");
    }

    public string Identifier => "delayed-rtmp";
    public IReadOnlyCollection<VideoStreamCodec> Codecs => [codec];
    public bool IsAvailable(VideoStreamCodec codec) => Codecs.Contains(codec);
    public IVideoDecoder Create(VideoStreamCodec codec, VideoDecoderOutput output)
    {
        if (decoders.Count != 0 && !decoders[^1].Disposed) throw new IOException("Outgoing decoder still active.");
        var decoder = new Delayed(this, output, hlg, decoders.Count == 0 ? 2 : 4);
        decoders.Add(decoder);
        return decoder;
    }
    public void OnVideoFrame(TimeSpan pts) => frames.Add(pts);
    public void OnAudioBuffer(TimeSpan time, ReadOnlySpan<short> samples, int rate, int channels) => audioCallbacks++;

    private sealed class FixedTime : TimeProvider { public override long GetTimestamp() => 0; }

    private sealed class Delayed(VideoDrainCheck test, VideoDecoderOutput output, bool hlg, int width) : IVideoDecoder
    {
        internal int Pushes, Drains;
        internal bool MetadataReceived;
        internal bool Disposed;
        internal byte[] Data = [];
        internal TimeSpan? Dts;
        private TimeSpan pending;
        private void Emit() => output(hlg
            ? new ScreenFrame(new byte[6 * width], width, 2) { Format = VideoLayerFormat.P010HlgBt2020 }
            : new ScreenFrame(new byte[3 * width], width, 2), pending, TimeSpan.FromMilliseconds(400));
        public void Push(ReadOnlySpan<byte> data, TimeSpan pts, TimeSpan? dts)
        {
            ObjectDisposedException.ThrowIf(Disposed, this);
            if (data is [0, 0, 0, 1, 6, 0x80] or [0, 0, 0, 1, 0x4e, 1, 0x80] or [0x2a, 1, 0x80])
            {
                MetadataReceived = true;
                return;
            }
            if (++Pushes > 1) Emit();
            Data = data.ToArray();
            Dts = dts;
            pending = pts;
        }
        public void Drain()
        {
            ObjectDisposedException.ThrowIf(Disposed, this);
            Drains++;
            test.onDrain?.Invoke();
            Emit();
        }
        public void Reset() => throw new IOException("The outgoing decoder must be released.");
        public void Dispose()
        {
            ObjectDisposedException.ThrowIf(Disposed, this);
            Disposed = true;
            test.onRelease?.Invoke();
        }
    }
}
