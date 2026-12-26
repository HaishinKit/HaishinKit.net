using System.IO;
using System.Buffers;
using System.Buffers.Binary;
using HaishinKit.Playback;
using HaishinKit.Codecs;

namespace HaishinKit.Streaming.Rtmp;

internal sealed partial class RtmpMediaDecoder(DecodedMediaPlayback playback, Action<byte, int>? countMedia = null,
    VideoCodecRegistry? videoCodecs = null, bool hlg = false, bool useVulkanAv1 = false) : IDisposable
{
    /// <summary>Video track to decode. Zero selects the default, including untagged video.</summary>
    public byte VideoTrackId { get; init; }

    /// <summary>Audio track to decode. Zero selects the default, including untagged audio.</summary>
    public byte AudioTrackId { get; init; }

    private RtmpAudioPlayback audio = new(playback);
    private IVideoDecoder? video;
    private VideoStreamCodec videoCodec;
    private byte[]? videoConfiguration;
    private byte[] parameterSets = [];
    private int completeHevcSetMask;
    private byte[]?[]? earlyHevcSets;
    private ArrayBufferWriter<byte>? earlyAv1Obus;
    private MemoryStream? spareAnnexB;
    private MediaStamp? lastPictureDts;
    private int lengthSize;
    private bool needsKeyframe = true;
    private uint? origin;
    private long sourceMilliseconds;
    private (bool FullRange, bool Bt709)? vp8Color;

    // SequenceEnd and sequence changes may drain asynchronous GPU decoders.
    internal CancellationToken Cancellation { get; init; }
    internal Action<byte, uint, ReadOnlySpan<byte>>? AggregateData { get; init; }
    internal Action<bool, uint, int>? TimestampReceived { get; init; }
    internal Action<RtmpColorInfo?, uint, int>? ColorInfoChanged { get; init; }
    private readonly record struct MediaStamp(uint Milliseconds, int Nanoseconds);

    private RtmpMediaTagReader? tagReader;

    public void Push(RtmpChunks.Message message) => Decode(message.Type, message.Timestamp, message.Payload);

    internal void PushPlayback(RtmpChunks.PlaybackMessage message) => Decode(message.Type, message.Timestamp, message.Payload.Span);

    private void Decode(byte type, uint stamp, Span<byte> data)
    {
        tagReader ??= new RtmpMediaTagReader(DecodePayload, countMedia)
        {
            VideoTrackId = VideoTrackId,
            AudioTrackId = AudioTrackId,
            AggregateData = AggregateData,
            TimestampReceived = TimestampReceived
        };
        tagReader.Read(type, stamp, data);
    }

    private void DecodePayload(byte type, uint milliseconds, int nanoseconds, ReadOnlySpan<byte> data)
    {
        var stamp = new MediaStamp(milliseconds, nanoseconds);
        if (type == 8 && data.Length >= 2)
            audio.Push(data, stamp, this);
        else if (type == 9 && data.Length >= 5)
        {
            if (Cancellation.IsCancellationRequested)
            {
                playback.DiscardRetainedAudio();
                Cancellation.ThrowIfCancellationRequested();
            }
            if ((data[0] & 0x8f) == 0x84)
            {
                if (RtmpVideoMetadata.TryDecode(data, out var info))
                    ColorInfoChanged?.Invoke(info, stamp.Milliseconds, stamp.Nanoseconds);
                return;
            }
            DecodeVideo(data, stamp);
        }
    }

    private VideoStreamCodec ReadEnhancedVideoCodec(ReadOnlySpan<byte> fourCc) => fourCc switch
    {
        var cc when cc.SequenceEqual("hvc1"u8) => VideoStreamCodec.HevcAnnexB,
        var cc when cc.SequenceEqual("av01"u8) => VideoStreamCodec.Av1,
        _ when hlg => throw new NotSupportedException("HLG playback requires Enhanced RTMP HEVC Main10 or AV1 Main10."),
        var cc when cc.SequenceEqual("avc1"u8) => VideoStreamCodec.H264AnnexB,
#if !WINDOWS
        _ when !OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS() =>
            throw new NotSupportedException("This Enhanced RTMP video format is unavailable on the portable target."),
#endif
        var cc when cc.SequenceEqual("vp08"u8) => VideoStreamCodec.Vp8,
        var cc when cc.SequenceEqual("vp09"u8) => VideoStreamCodec.Vp9,
        _ => throw new NotSupportedException("Unsupported Enhanced RTMP video FourCC.")
    };

    private void DecodeVideo(ReadOnlySpan<byte> data, MediaStamp stamp)
    {
        bool keyframe = (data[0] & 0x70) == 0x10;
        VideoStreamCodec codec;
        int packetType;
        if ((data[0] & 0x80) != 0)
        {
            packetType = data[0] & 15;
            if (packetType > 3) return;
            codec = ReadEnhancedVideoCodec(data[1..5]);
            data = data[5..];
        }
        else
        {
            if (hlg) throw new NotSupportedException("HLG playback requires Enhanced RTMP HEVC or AV1.");
            if ((data[0] & 15) != 7) throw new NotSupportedException("RTMP input requires H.264.");
            codec = VideoStreamCodec.H264AnnexB;
            packetType = data[1];
            if (packetType > 2) return;
            // Only coded frames use the signed composition offset in a classic AVC header.
            data = packetType == 1 ? data[2..] : data[5..];
        }
        if (videoConfiguration is not null && codec != videoCodec)
        {
            if (hlg || codec == VideoStreamCodec.H264AnnexB || (packetType == 0 && !data.IsEmpty))
                throw new NotSupportedException("RTMP video codec changed during playback.");
            return;
        }
        if (packetType == 0)
        {
            if (!data.IsEmpty && !data.SequenceEqual(videoConfiguration))
                ConfigureVideo(codec, data);
            return;
        }
        if (codec == VideoStreamCodec.H264AnnexB && packetType == 1 && data.Length < 3)
            throw new InvalidDataException("Incomplete AVC composition time.");
        if (videoConfiguration is null)
            return;
        if (packetType == 2)
        {
            EndSequence();
            return;
        }
        if (data.IsEmpty || (needsKeyframe && !keyframe))
            return;
        if (codec is VideoStreamCodec.H264AnnexB or VideoStreamCodec.HevcAnnexB)
        {
            int offset = 0;
            if (packetType == 1)
            {
                if (codec == VideoStreamCodec.HevcAnnexB && data.Length <= 3)
                    throw new InvalidDataException("Incomplete HEVC coded frame.");
                offset = ReadCompositionOffset(data);
                data = data[3..];
            }
            if (!data.IsEmpty) DecodeAnnexB(data, stamp, offset);
            return;
        }

        bool hasPicture = codec != VideoStreamCodec.Av1 || !Av1Obu.IsAuxiliary(data);
        if (needsKeyframe && !hasPicture)
        {
            // Some senders split the AV1 sequence header and metadata from the picture.
            Av1Obu.Append(ref earlyAv1Obus, data);
            return;
        }
        TimeSpan dts = PictureDts(stamp, 0);
        if (hlg)
            video ??= CreateHlgDecoder(VideoStreamCodec.Av1);
        else if (codec == VideoStreamCodec.Av1)
            video ??= useVulkanAv1
                ? new Codecs.VulkanVideo.VulkanAv1DecoderFactory().Create(codec, QueueEnhancedVideo)
                : PlaybackCodecs.CreateDecoder(codec, playback.QueueVideo);
        else if (video is null)
        {
            // Commit vpcC only after any delayed VP8 pictures used the old colors.
            if (codec == VideoStreamCodec.Vp8)
            {
                var vpConfig = ReadVpConfiguration(videoConfiguration);
                vp8Color = ((vpConfig[2] & 1) != 0, vpConfig[5] == 1);
            }
            else vp8Color = null;
            video = PlaybackCodecs.CreateDecoder(codec, QueueEnhancedVideo, null, out var registration);
            if (video is IRtmpPlaybackDecoder vpx)
            {
                vpx.RtmpPlayback = true;
                // An application factory can return libvpx with a wrapped or multicast callback.
                if (registration is null)
                {
                    try { BindVpxOutput(vpx); }
                    catch (MissingMethodException) { } // Older base assemblies keep QueueEnhancedVideo.
                }
            }
        }
        // HLG format validation uses the decoded bitstream, including the in-band sequence header.
        if (codec == VideoStreamCodec.Av1 && needsKeyframe && (videoConfiguration.Length > 4 || earlyAv1Obus != null))
        {
            var prefix = earlyAv1Obus is null ? default : earlyAv1Obus.WrittenSpan;
            data = (byte[])[.. videoConfiguration.AsSpan(4), .. prefix, .. data];
            earlyAv1Obus = null;
        }
        playback.PushVideo(video, data, dts, null, Cancellation);
        if (hasPicture) lastPictureDts = stamp;
        needsKeyframe = false;
    }

    // Resolve the optional base method before any pictures can be delivered.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void BindVpxOutput(IRtmpPlaybackDecoder decoder) => decoder.BindRtmpOutput(playback, vp8Color);

    private IVideoDecoder CreateHlgDecoder(VideoStreamCodec codec)
    {
        VideoDecoderOutput output;
        try { output = BindHlgOutput(); }
        catch (MissingMethodException) { output = QueueHlgVideo; } // Older base SDK.
        return useVulkanAv1 && codec == VideoStreamCodec.Av1
            ? new Codecs.VulkanVideo.VulkanAv1DecoderFactory(hlg: true).Create(codec, output)
            : PlaybackCodecs.CreateHlgDecoder(codec, output);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private VideoDecoderOutput BindHlgOutput() => playback.QueueHlgVideo;

    private void ConfigureVideo(VideoStreamCodec codec, ReadOnlySpan<byte> data)
    {
        if (codec is VideoStreamCodec.H264AnnexB or VideoStreamCodec.HevcAnnexB)
        {
            // Validate the whole record before changing the active NAL framing.
            if (codec == VideoStreamCodec.HevcAnnexB)
                ReadHevcConfiguration(data);
            else
                (lengthSize, parameterSets) = LengthPrefixedNal.ReadAvcConfiguration(data, requireValidSets: true);
        }
        else if (codec == VideoStreamCodec.Av1)
        {
            if (data.Length < 4 || data[0] != 0x81)
                throw new InvalidDataException("Invalid AV1 decoder configuration.");
            earlyAv1Obus = null;
        }
        else
        {
            var vpConfig = ReadVpConfiguration(data);
            if (codec == VideoStreamCodec.Vp8 && vpConfig[5] is not (1 or 2 or 5 or 6))
                throw new NotSupportedException("VP8 scene video requires a BT.601, BT.709, or unspecified color matrix.");
        }
        if (videoCodec != codec) lastPictureDts = null;
        if (lastPictureDts.HasValue) playback.BeginAudioRetention();
        videoCodec = codec;
        videoConfiguration = data.ToArray();
        needsKeyframe = true;
    }

    private static ReadOnlySpan<byte> ReadVpConfiguration(ReadOnlySpan<byte> data)
    {
        if (data.Length == 12 && data[..4].SequenceEqual(new byte[] { 1, 0, 0, 0 }))
            data = data[4..];
        else if (data.Length == 9 && data[0] == 1)
            data = data[1..];
        if (data.Length != 8 || BinaryPrimitives.ReadUInt16BigEndian(data[6..]) != 0)
            throw new InvalidDataException("Invalid VP decoder configuration.");
        return data;
    }

    private void ReadHevcConfiguration(ReadOnlySpan<byte> data)
    {
#if WINDOWS
        // Both the default Windows path and an explicitly selected MFT require Main10.
        if (hlg && PlaybackCodecs.HlgFactory(VideoStreamCodec.HevcAnnexB) is
                (null or CodecCapabilities.HlgSelection { UsesMediaFoundation: true }) &&
            (data.Length < 23 || data[0] != 1 || (data[1] & 31) != 2 ||
             (data[16] & 3) != 1 || (data[17] & 7) != 2 || (data[18] & 7) != 2))
            throw new NotSupportedException("HLG playback requires Main10 4:2:0.");
#endif
        if (data.Length < 23 || data[0] != 1)
            throw new InvalidDataException("Invalid HEVC decoder configuration.");
        int nalLengthSize = (data[21] & 3) + 1;
        int arrays = data[22];
        int complete = 0;
        data = data[23..];
        using var annexB = new MemoryStream();
        for (int i = 0; i < arrays; i++)
        {
            if (data.Length < 3)
                throw new InvalidDataException("Incomplete HEVC parameter array.");
            int type = data[0] & 63;
            int count = BinaryPrimitives.ReadUInt16BigEndian(data[1..]);
            // array_completeness is per NAL type. An incomplete array can be
            // supplemented by additional sets of the same type before the IDR.
            if (type is >= 32 and <= 34 && count != 0 && (data[0] & 0x80) != 0)
                complete |= 1 << (type - 32);
            data = data[3..];
            for (int j = 0; j < count; j++)
            {
                var unit = LengthPrefixedNal.Append(annexB, ref data, 2);
                if (type < 32 || ReadHevcNalType(unit) != type)
                    throw new InvalidDataException("Invalid HEVC configuration NAL type.");
            }
        }
        if (!data.IsEmpty)
            throw new InvalidDataException("Unexpected data after HEVC parameter arrays.");
        // Only a fully validated, changed configuration supersedes in-band sets.
        completeHevcSetMask = complete;
        earlyHevcSets = null;
        parameterSets = annexB.ToArray();
        lengthSize = nalLengthSize;
    }

    private void ReleaseVideo(bool drain)
    {
        using var decoder = video;
        video = null;
        if (drain) playback.DrainVideo(decoder, Cancellation);
    }

    private void EndSequence()
    {
        videoConfiguration = null;
        parameterSets = [];
        earlyHevcSets = null;
        earlyAv1Obus = null;
        needsKeyframe = true;
        playback.DiscardRetainedAudio();
        ReleaseVideo(drain: true);
    }

    internal void Drain(CancellationToken cancellationToken)
    {
        playback.DiscardRetainedAudio();
        playback.DrainVideo(video, cancellationToken);
    }

    private void DecodeAnnexB(ReadOnlySpan<byte> data, MediaStamp stamp, int offset)
    {
        // Push borrows the bytes synchronously. A reentrant decoder callback must
        // never overwrite the access unit still being consumed.
        var annexB = spareAnnexB ?? new MemoryStream();
        spareAnnexB = null;
        annexB.SetLength(0);
        if (needsKeyframe) annexB.Write(parameterSets);
        bool hasPicture = false;
        while (!data.IsEmpty)
        {
            var unit = LengthPrefixedNal.Append(annexB, ref data, lengthSize);
            hasPicture |= videoCodec == VideoStreamCodec.HevcAnnexB
                ? ReadHevcNalType(unit) <= 31
                : (unit[0] & 0x9f) is >= 1 and <= 5 or 19 or 20 or 21;
        }
        ReadOnlyMemory<byte> accessUnit = annexB.GetBuffer().AsMemory(0, (int)annexB.Length);
        if (needsKeyframe && videoCodec == VideoStreamCodec.HevcAnnexB)
            accessUnit = SupplyHevcSets(accessUnit, hasPicture);
        if (needsKeyframe && !hasPicture) return;
        TimeSpan dts = PictureDts(stamp, offset);
        TimeSpan pts = dts + TimeSpan.FromMilliseconds(offset);
        video ??= hlg ? CreateHlgDecoder(videoCodec)
            : PlaybackCodecs.CreateDecoder(videoCodec, playback.QueueVideo);
        playback.PushVideo(video, accessUnit.Span, pts, dts, Cancellation);
        if (annexB.Capacity <= 256 * 1024) spareAnnexB = annexB;
        // Keep forwarding standalone SEI and parameter sets without advancing picture time.
        if (hasPicture) lastPictureDts = stamp;
        needsKeyframe = false;
    }

    private TimeSpan PictureDts(MediaStamp stamp, int offset)
    {
        if (needsKeyframe && lastPictureDts is { } previous)
        {
            // A header can carry a placeholder timestamp. Compare only picture
            // DTS on this track, allowing the 32-bit millisecond clock to wrap.
            int delta = unchecked((int)(stamp.Milliseconds - previous.Milliseconds));
            bool reset = delta < 0 || (delta == 0 && stamp.Nanoseconds < previous.Nanoseconds);
            try
            {
                ReleaseVideo(drain: !reset);
                Cancellation.ThrowIfCancellationRequested();
                if (reset)
                {
                    // Timestamp anchors to whole milliseconds, leaving ModEx fractions in each PTS.
                    int shift = unchecked((int)(stamp.Milliseconds - origin.GetValueOrDefault()));
                    var firstPts = TimeSpan.FromMilliseconds(offset) + TimeSpan.FromTicks(stamp.Nanoseconds / 100);
                    ResetPlayback(TimeSpan.FromMilliseconds(shift), firstPts);
                    origin = null;
                }
            }
            finally
            {
                playback.DiscardRetainedAudio();
            }
        }
        return Timestamp(stamp);
    }

    private void ResetPlayback(TimeSpan shift, TimeSpan firstPts)
    {
        if (firstPts > TimeSpan.Zero)
        {
            try
            {
                ResetWithPresentationTime(shift, firstPts);
                return;
            }
            catch (MissingMethodException)
            {
                // A host loading a previous base assembly only supports DTS-based resets.
            }
        }
        playback.ResetTimeline(shift);
    }

    // Resolve the new overload only inside the guarded call, never when JIT-compiling PictureDts.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private void ResetWithPresentationTime(TimeSpan shift, TimeSpan firstPts) =>
        playback.ResetTimeline(shift, firstPts);

    // Some senders split in-band VPS/SPS/PPS across tags before the first picture.
    // Keep at most one of each, bounded by the 16-bit hvcC parameter length.
    private ReadOnlyMemory<byte> SupplyHevcSets(ReadOnlyMemory<byte> accessUnit, bool hasPicture)
    {
        var payload = accessUnit[parameterSets.Length..];
        if (!hasPicture)
        {
            foreach (var unit in AnnexB.Enumerate(payload))
            {
                int type = unit.Span[0] >> 1;
                if (type is >= 32 and <= 34 && (completeHevcSetMask & (1 << (type - 32))) == 0 &&
                    unit.Length <= ushort.MaxValue)
                    (earlyHevcSets ??= new byte[3][])[type - 32] = unit.ToArray();
            }
            return accessUnit;
        }

        // Prefer the actual keyframe over earlier tags.
        if (earlyHevcSets is not { } sets) return accessUnit;
        earlyHevcSets = null;
        foreach (var unit in AnnexB.Enumerate(payload))
        {
            int type = unit.Span[0] >> 1;
            if (type is >= 32 and <= 34) sets[type - 32] = null;
        }
        if (sets is [null, null, null]) return accessUnit;
        using var combined = new MemoryStream();
        combined.Write(parameterSets);
        foreach (var set in sets)
        {
            if (set == null) continue;
            combined.Write([0, 0, 0, 1]);
            combined.Write(set);
        }
        combined.Write(payload.Span);
        return combined.GetBuffer().AsMemory(0, (int)combined.Length);
    }

    private VideoCodecRegistry PlaybackCodecs => videoCodecs ?? VideoCodecRegistry.Shared;

    private void QueueHlgVideo(HaishinKit.Mixer.Screens.ScreenFrame frame, TimeSpan position, TimeSpan duration)
    {
        if (playback.VideoCancellation.IsCancellationRequested) return;
        long pixels = (long)frame.Width * frame.Height;
        if (frame.Format != HaishinKit.Mixer.Video.VideoLayerFormat.P010HlgBt2020 ||
            frame.Width <= 0 || frame.Height <= 0 || ((frame.Width | frame.Height) & 1) != 0 ||
            pixels > int.MaxValue / 3 || frame.Pixels.Length != pixels * 3)
            throw new InvalidDataException("The selected HLG decoder must output packed BT.2020 HLG P010.");
        QueueVideo(frame, position, duration);
    }

    private void QueueEnhancedVideo(HaishinKit.Mixer.Screens.ScreenFrame frame, TimeSpan position, TimeSpan duration)
    {
        if (playback.VideoCancellation.IsCancellationRequested) return;
        // VP8 color metadata lives in vpcC, rather than the compressed picture.
        if (videoCodec == VideoStreamCodec.Vp8 && vp8Color is { } color && (color.FullRange || color.Bt709))
        {
            byte[] pixels = frame.Pixels.ToArray();
            HaishinKit.Mixer.Video.Nv12Color.ToLimitedBt601(pixels, frame.Width,
                frame.Width * frame.Height, color.FullRange, color.Bt709);
            frame = new(pixels, frame.Width, frame.Height);
        }
        QueueVideo(frame, position, duration);
    }

    private void QueueVideo(HaishinKit.Mixer.Screens.ScreenFrame frame, TimeSpan position, TimeSpan duration) =>
        playback.AddVideo(position, duration, frame);

    private static int ReadHevcNalType(ReadOnlySpan<byte> unit)
    {
        if (unit.Length < 2 || (unit[0] & 0x80) != 0 || (unit[1] & 7) == 0)
            throw new InvalidDataException("Invalid HEVC NAL header.");
        int type = unit[0] >> 1;
        if (type <= 34 && unit.Length == 2)
            throw new InvalidDataException("Empty HEVC picture or parameter set.");
        return type;
    }

    private TimeSpan Timestamp(MediaStamp time)
    {
        uint stamp = time.Milliseconds;
        if (origin is null)
        {
            origin = stamp;
            sourceMilliseconds = stamp;
            playback.MapObserverTimestamp = MapObserverTimestamp;
        }
        else
        {
            sourceMilliseconds += unchecked((int)(stamp - (uint)sourceMilliseconds));
        }
        long milliseconds = unchecked((int)(stamp - origin.Value));
        return TimeSpan.FromTicks(milliseconds * TimeSpan.TicksPerMillisecond + time.Nanoseconds / 100);
    }

    private TimeSpan MapObserverTimestamp(TimeSpan decodedPts)
    {
        // The legacy playout clock uses a signed 32-bit delta from origin. For
        // observations, choose the copy nearest the last unwrapped source stamp.
        // This keeps delayed decoder frames on their original side of a wrap.
        const long period = (1L << 32) * TimeSpan.TicksPerMillisecond;
        long sourceTicks = sourceMilliseconds * TimeSpan.TicksPerMillisecond;
        long relativeTicks = sourceTicks - origin.GetValueOrDefault() * TimeSpan.TicksPerMillisecond;
        long delta = (decodedPts.Ticks - relativeTicks) % period;
        if (delta >= period / 2)
            delta -= period;
        else if (delta < -period / 2)
            delta += period;
        return TimeSpan.FromTicks(sourceTicks + delta);
    }

    private static int ReadCompositionOffset(ReadOnlySpan<byte> data) =>
        RtmpChunks.Read24(data) << 8 >> 8;

    public void Dispose()
    {
        spareAnnexB = null;
        earlyHevcSets = null;
        earlyAv1Obus = null;
        playback.DiscardRetainedAudio();
        playback.MapObserverTimestamp = null;
        using (audio)
        {
            ReleaseVideo(drain: false);
        }
    }
}
