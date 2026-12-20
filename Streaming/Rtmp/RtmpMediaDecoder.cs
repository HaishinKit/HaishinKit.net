using System.IO;
using System.Buffers.Binary;
using HaishinKit.Playback;
#if WINDOWS
using HaishinKit.Codecs.MediaFoundation;
#endif
using HaishinKit.Codecs;

namespace HaishinKit.Streaming.Rtmp;

internal sealed class RtmpMediaDecoder(DecodedMediaPlayback playback, Action<byte, int>? countMedia = null,
    VideoCodecRegistry? videoCodecs = null, bool hlg = false, bool useVulkanAv1 = false) : IDisposable
{
    /// <summary>Video track to decode. Zero selects the default, including untagged video.</summary>
    public byte VideoTrackId { get; init; }

    /// <summary>Audio track to decode. Zero selects the default, including untagged audio.</summary>
    public byte AudioTrackId { get; init; }

#if WINDOWS
    private readonly MediaFoundationAudioDecoder audioDecoder = new(playback);
#else
    private readonly AacPlayback audioDecoder = new(playback);
#endif
    private bool aacConfigured;
    private IVideoDecoder? avc;
    private IVideoDecoder? hevc;
    private string? enhancedCodec;
    private byte[] enhancedConfiguration = [];
    private byte[] configuration = [];
    private byte[] avcRecord = [];
    private int lengthSize;
    private bool needsKeyframe = true;
    private uint? origin;
    private long sourceMilliseconds;
    private (bool FullRange, bool Bt709)? vp8Color;
    private IVideoDecoder? enhancedVideo;
    private AudioCodec? opus;
    private byte[] opusConfiguration = [];
    private int opusPreSkip;
    private float opusGain;
#if WINDOWS
    private IVideoDecoder? hlgDecoder;
    private byte[] hlgConfiguration = [];
#endif

    // SequenceEnd and new sequence headers may drain asynchronous GPU decoders.
    internal CancellationToken Cancellation { get; init; }
    internal Action<byte, uint, ReadOnlySpan<byte>>? AggregateData { get; init; }
    internal Action<bool, uint, int>? TimestampReceived { get; init; }
    internal Action<RtmpColorInfo?, uint, int>? ColorInfoChanged { get; init; }
    private readonly record struct MediaStamp(uint Milliseconds, int Nanoseconds);

    public void Push(RtmpChunks.Message message)
    {
        // Aggregate messages carry FLV sub-tags with timestamps relative to the first tag.
        if (message.Type == 22)
        {
            Span<byte> data = message.Payload;
            uint? first = null;
            while (!data.IsEmpty)
            {
                if (data.Length < 15)
                    throw new InvalidDataException("Incomplete RTMP aggregate tag.");
                int size = RtmpChunks.Read24(data[1..]);
                if (size > data.Length - 15 || BinaryPrimitives.ReadUInt32BigEndian(data[(11 + size)..]) != 11 + size)
                    throw new InvalidDataException("Invalid RTMP aggregate tag.");
                uint stamp = (uint)RtmpChunks.Read24(data[4..]) | (uint)data[7] << 24;
                first ??= stamp;
                uint timestamp = unchecked(message.Timestamp + stamp - first.Value);
                if (data[0] is 18 or 15)
                    AggregateData?.Invoke(data[0], timestamp, data.Slice(11, size));
                else
                    Decode(data[0], timestamp, data.Slice(11, size));
                data = data[(15 + size)..];
            }
        }
        else
            Decode(message.Type, message.Timestamp, message.Payload);
    }

    private void Decode(byte type, uint stamp, Span<byte> data)
    {
        countMedia?.Invoke(type, data.Length);
        byte selected = type == 9 ? VideoTrackId : AudioTrackId;
        if (data.IsEmpty || !(type == 8 && data[0] >> 4 == 9 || type == 9 && (data[0] & 0x80) != 0))
        {
            if (selected == 0) DecodePayload(type, new(stamp, 0), data);
            return;
        }

        int? nanos = null;
        int cursor = (data[0] & 15) == 7 ? RtmpModEx.Read(data, out nanos) : 0;
        int multitrack = type == 9 ? RtmpMultitrack.Video : RtmpMultitrack.Audio;
        if ((data[cursor] & 15) == multitrack)
        {
            DecodeTracks(type, stamp, nanos, data[0], data[cursor..], selected, multitrack);
            return;
        }

        if (selected != 0) return;
        if (nanos.HasValue)
            TimestampReceived?.Invoke(type == 9, stamp, nanos.Value);
        // Remove the ModEx prefix for synchronous decoding, then restore the wire data.
        byte control = data[cursor];
        data[cursor] = (byte)((data[0] & 0xf0) | (control & 15));
        try { DecodePayload(type, new(stamp, nanos ?? 0), data[cursor..]); }
        finally { data[cursor] = control; }
    }

    private void DecodeTracks(byte type, uint stamp, int? nanos, byte outer, Span<byte> data, byte selected, int multitrack)
    {
        if (data.Length < 7)
            throw new InvalidDataException("Incomplete RTMP multitrack header.");
        int mode = data[1] >> 4;
        int packet = data[1] & 15;
        if (mode > 2 || packet == multitrack || packet == 7)
            throw new InvalidDataException("Invalid RTMP multitrack mode or nested packet type.");

        // OneTrack and ManyTracks share one FourCC. ManyTracksManyCodecs repeats
        // the FourCC before each track ID. Only OneTrack omits the 24-bit size.
        uint codec = BinaryPrimitives.ReadUInt32BigEndian(data[2..]);
        int cursor = mode == 2 ? 2 : 6;
        Span<byte> original = stackalloc byte[5];
        do
        {
            if (mode == 2)
            {
                if (data.Length - cursor < 4)
                    throw new InvalidDataException("Incomplete RTMP track FourCC.");
                codec = BinaryPrimitives.ReadUInt32BigEndian(data[cursor..]);
                cursor += 4;
            }
            if (data.Length - cursor < (mode == 0 ? 1 : 4))
                throw new InvalidDataException("Incomplete RTMP track header.");
            byte id = data[cursor++];
            int size = data.Length - cursor;
            if (mode != 0)
            {
                size = RtmpChunks.Read24(data[cursor..]);
                cursor += 3;
                if (size > data.Length - cursor)
                    throw new InvalidDataException("Incomplete RTMP track payload.");
            }
            if (id == selected)
            {
                if (nanos.HasValue) TimestampReceived?.Invoke(type == 9, stamp, nanos.Value);
                // Reuse the five bytes immediately before the payload for the
                // ordinary enhanced tag header. Never copy the compressed picture.
                Span<byte> tag = data.Slice(cursor - 5, 5 + size);
                tag[..5].CopyTo(original);
                tag[0] = (byte)((outer & 0xf0) | packet);
                BinaryPrimitives.WriteUInt32BigEndian(tag[1..], codec);
                try { DecodePayload(type, new(stamp, nanos ?? 0), tag); }
                finally { original.CopyTo(tag); }
            }
            cursor += size;
        } while (cursor < data.Length);
    }

    private void DecodePayload(byte type, MediaStamp stamp, ReadOnlySpan<byte> data)
    {
        if (type == 8 && data.Length >= 2)
        {
            bool enhanced = data[0] >> 4 == 9;
            if (enhanced && (data.Length < 5 || !data[1..5].SequenceEqual("mp4a"u8)))
            {
                DecodeOpus(data, stamp);
                return;
            }
            if (opus is not null)
                throw new NotSupportedException("RTMP audio codec changed during playback.");
            if (!enhanced && data[0] >> 4 != 10)
                throw new NotSupportedException("RTMP input requires AAC-LC.");
            int packetType = enhanced ? data[0] & 15 : data[1];
            data = data[(enhanced ? 5 : 2)..];
            if (packetType == 0)
            {
                // Some remuxers emit a placeholder before the actual AudioSpecificConfig.
                if (data.IsEmpty)
                    return;
                if (data.Length < 2 || data[0] >> 3 != 2 || (data[1] & 4) != 0)
                    throw new NotSupportedException("RTMP input requires AAC-LC with 1024 samples per frame.");
#if WINDOWS
                int rate = MediaFoundationAudioDecoder.AacSampleRate((data[0] & 7) << 1 | data[1] >> 7);
                audioDecoder.ConfigureAac(rate, data[1] >> 3 & 15);
#else
                audioDecoder.Configure(data);
#endif
                aacConfigured = true;
            }
            else if (packetType == 1 && aacConfigured && !data.IsEmpty)
                audioDecoder.DecodeAac(data, Timestamp(stamp));
            else if (enhanced && packetType == 2)
                aacConfigured = false;
        }
        else if (type == 9 && data.Length >= 5)
        {
            if ((data[0] & 0x8f) == 0x84)
            {
                if (RtmpVideoMetadata.TryDecode(data, out var info))
                    ColorInfoChanged?.Invoke(info, stamp.Milliseconds, stamp.Nanoseconds);
                return;
            }
            if (!hlg && (data[0] & 0x80) != 0 && data[1..5].SequenceEqual("avc1"u8))
            {
                if (enhancedCodec is not null)
                    throw new NotSupportedException("RTMP video codec changed during playback.");
                int packetType = data[0] & 15;
                bool key = (data[0] & 0x70) == 0x10;
                data = data[5..];
                int offset = 0;
                if (packetType == 1)
                {
                    if (data.Length < 3) throw new InvalidDataException("Incomplete AVC composition time.");
                    offset = ReadCompositionOffset(data);
                    data = data[3..];
                }
                DecodeAvc(packetType, key, offset, data, stamp);
                return;
            }
#if WINDOWS
            if (hlg)
            {
                if ((data[0] & 0x80) != 0 && (data[1..5].SequenceEqual("av01"u8) ||
                    data[1..5].SequenceEqual("hvc1"u8) && PlaybackCodecs.HlgFactory(VideoStreamCodec.HevcAnnexB) != null))
                {
                    if (hlgConfiguration.Length != 0)
                        throw new NotSupportedException("RTMP HLG video codec changed during playback.");
                    DecodeEnhancedVideo(data, stamp);
                }
                else
                {
                    if (enhancedCodec is not null)
                        throw new NotSupportedException("RTMP HLG video codec changed during playback.");
                    DecodeHlgVideo(data, stamp);
                }
                return;
            }
            if ((data[0] & 0x80) != 0)
            {
                DecodeEnhancedVideo(data, stamp);
                return;
            }
            if (enhancedCodec is not null)
                throw new NotSupportedException("RTMP video codec changed during playback.");
#else
            if ((data[0] & 0x80) != 0)
            {
                bool vpx = !hlg && (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) &&
                    (data[1..5].SequenceEqual("vp08"u8) || data[1..5].SequenceEqual("vp09"u8));
                if (!data[1..5].SequenceEqual("hvc1"u8) && !data[1..5].SequenceEqual("av01"u8) && !vpx)
                    throw new NotSupportedException("This Enhanced RTMP video format is unavailable on the portable target.");
                DecodeEnhancedVideo(data, stamp);
                return;
            }
            if (hlg) throw new NotSupportedException("HLG playback requires Enhanced RTMP HEVC or AV1.");
            if (enhancedCodec is not null)
                throw new NotSupportedException("RTMP video codec changed during playback.");
#endif
            if ((data[0] & 15) != 7)
                throw new NotSupportedException("RTMP input requires H.264.");
            if (data[1] <= 2)
                DecodeAvc(data[1], data[0] >> 4 == 1, ReadCompositionOffset(data[2..]), data[5..], stamp);
        }
    }

    private void DecodeOpus(ReadOnlySpan<byte> data, MediaStamp stamp)
    {
        if (data.Length < 5 || !data[1..5].SequenceEqual("Opus"u8))
            throw new NotSupportedException("Unsupported Enhanced RTMP audio format.");
        if (aacConfigured)
            throw new NotSupportedException("RTMP audio codec changed during playback.");
        int packetType = data[0] & 15;
        data = data[5..];
        if (packetType == 0)
        {
            if (data.SequenceEqual(opusConfiguration) && opus is not null)
                return;
            if (data.Length < 19 || !data.StartsWith("OpusHead"u8) ||
                data[8] is < 1 or > 15 || data[9] is not (1 or 2) || data[18] != 0)
                throw new InvalidDataException("Expected a mono or stereo OpusHead with channel mapping family zero.");
            opus?.Dispose();
            opus = null;
            opus = AudioCodec.CreateOpusPlaybackDecoder();
            opusConfiguration = data.ToArray();
            opusPreSkip = BinaryPrimitives.ReadUInt16LittleEndian(data[10..]);
            opusGain = MathF.Pow(10, BinaryPrimitives.ReadInt16LittleEndian(data[16..]) / 5120f);
        }
        else if (packetType == 2)
        {
            opus?.Dispose();
            opus = null;
        }
        else if (packetType == 1 && opus is not null &&
            opus.Decode(data, out var observedPcm, out int observedChannels) is { } pcm)
        {
            TimeSpan pts = Timestamp(stamp);
            playback.ObserveDecoderAudio(pts, observedPcm, 48000, observedChannels);
            int skip = Math.Min(opusPreSkip, pcm.Length / 2);
            opusPreSkip -= skip;
            if (skip * 2 == pcm.Length)
                return;
            if (skip != 0)
                pcm = pcm[(skip * 2)..];
            if (opusGain != 1)
                for (int i = 0; i < pcm.Length; i++)
                    pcm[i] = (short)Math.Clamp(MathF.Round(pcm[i] * opusGain), short.MinValue, short.MaxValue);
            playback.AddAudio(pts + TimeSpan.FromTicks(skip * TimeSpan.TicksPerSecond / 48000), pcm);
        }
    }

    private void DecodeEnhancedVideo(ReadOnlySpan<byte> data, MediaStamp stamp)
    {
        int packetType = data[0] & 15;
        if (packetType is not (0 or 1 or 2 or 3))
            return;
        bool keyframe = ((data[0] >> 4) & 7) == 1;
        string codec = data[1..5] switch
        {
            var cc when cc.SequenceEqual("hvc1"u8) => "hvc1",
            var cc when cc.SequenceEqual("vp08"u8) => "vp08",
            var cc when cc.SequenceEqual("vp09"u8) => "vp09",
            var cc when cc.SequenceEqual("av01"u8) => "av01",
            _ => throw new NotSupportedException("Unsupported Enhanced RTMP video FourCC.")
        };
        data = data[5..];
        if (packetType == 0)
        {
            // An encoder can emit an empty SequenceStart before it has codec extradata.
            if (data.IsEmpty)
                return;
            if (avcRecord.Length != 0 || (enhancedCodec is not null && codec != enhancedCodec))
                throw new NotSupportedException("RTMP video codec changed during playback.");
            if (enhancedCodec == codec && data.SequenceEqual(enhancedConfiguration))
                return;
            (bool FullRange, bool Bt709)? nextVp8Color = null;
            if (codec == "hvc1")
                ReadHevcConfiguration(data);
            else if (codec == "av01")
            {
                if (data.Length < 4 || data[0] != 0x81)
                    throw new InvalidDataException("Invalid AV1 decoder configuration.");
                // In HLG mode, the native decoder validates the decoded bitstream rather than container hints.

            }
            else
            {
                ReadOnlySpan<byte> vpConfig = ReadVpConfiguration(data);
                if (codec == "vp08")
                {
                    if (vpConfig[5] is not (1 or 2 or 5 or 6))
                        throw new NotSupportedException("VP8 scene video requires a BT.601, BT.709, or unspecified color matrix.");
                    nextVp8Color = ((vpConfig[2] & 1) != 0, vpConfig[5] == 1);
                }
            }
            // A new sequence can replace HEVC parameters without a SequenceEnd.
            hevc?.Drain(Cancellation);
            enhancedVideo?.Drain(Cancellation);
            ResetEnhancedVideo();
            vp8Color = nextVp8Color;
            enhancedConfiguration = data.ToArray();
            enhancedCodec = codec;
            return;
        }
        if (codec != enhancedCodec)
            return;
        if (packetType == 2)
        {
            hevc?.Drain(Cancellation);
            enhancedVideo?.Drain(Cancellation);
            ResetEnhancedVideo();
            enhancedCodec = null;
            enhancedConfiguration = [];
            return;
        }
        if (data.IsEmpty || (needsKeyframe && !keyframe))
            return;

        TimeSpan dts = Timestamp(stamp);
        if (codec == "hvc1")
        {
            int offset = 0;
            if (packetType == 1)
            {
                if (data.Length <= 3)
                    throw new InvalidDataException("Incomplete HEVC coded frame.");
                offset = ReadCompositionOffset(data);
                data = data[3..];
            }
            using var annexB = ReadLengthPrefixedPicture(data, needsKeyframe ? configuration : []);
            hevc ??= hlg ? PlaybackCodecs.CreateHlgDecoder(VideoStreamCodec.HevcAnnexB, QueueHlgVideo)
                : PlaybackCodecs.CreateDecoder(VideoStreamCodec.HevcAnnexB, playback.QueueVideo);
            hevc.Push(annexB.GetBuffer().AsSpan(0, (int)annexB.Length), dts + TimeSpan.FromMilliseconds(offset), dts);
        }
        else
        {
            var format = codec switch { "vp08" => VideoStreamCodec.Vp8, "vp09" => VideoStreamCodec.Vp9, _ => VideoStreamCodec.Av1 };
            if (hlg)
                enhancedVideo ??= CreateHlgAv1();
            else if (codec == "av01" && useVulkanAv1)
                enhancedVideo ??= new Codecs.VulkanVideo.VulkanAv1DecoderFactory().Create(format, QueueEnhancedVideo);
            if (enhancedVideo is null)
            {
                enhancedVideo = PlaybackCodecs.CreateDecoder(format, QueueEnhancedVideo);
                // VP9 signals color in the bitstream. VP8 uses the container's vpcC.
                if (enhancedVideo is IRtmpPlaybackDecoder vpx)
                    vpx.RtmpPlayback = true;
            }
            // HLG format validation uses the decoded bitstream, including the in-band sequence header.
            if (codec == "av01" && needsKeyframe && enhancedConfiguration.Length > 4)
                data = (byte[])[.. enhancedConfiguration.AsSpan(4), .. data];
            enhancedVideo.Push(data, dts);
        }
        needsKeyframe = false;
    }

    private IVideoDecoder CreateHlgAv1() => useVulkanAv1
        ? new Codecs.VulkanVideo.VulkanAv1DecoderFactory(hlg: true).Create(VideoStreamCodec.Av1, QueueHlgVideo)
        : PlaybackCodecs.CreateHlgDecoder(VideoStreamCodec.Av1, QueueHlgVideo);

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

#if WINDOWS
    private void DecodeHlgVideo(ReadOnlySpan<byte> data, MediaStamp stamp)
    {
        if ((data[0] & 0x80) == 0 || !data[1..5].SequenceEqual("hvc1"u8))
            throw new NotSupportedException("HLG playback requires Enhanced RTMP HEVC Main10 or AV1 Main10.");

        int packetType = data[0] & 15;
        bool keyframe = ((data[0] >> 4) & 7) == 1;
        data = data[5..];
        if (packetType == 0)
        {
            if (data.IsEmpty || data.SequenceEqual(hlgConfiguration))
                return;
            if (hlgConfiguration.Length != 0)
                throw new NotSupportedException("HEVC configuration changed during HLG playback.");
            ReadHevcConfiguration(data);
            hlgConfiguration = data.ToArray();
            return;
        }

        if (packetType == 2)
        {
            hlgDecoder?.Drain(Cancellation);
            hlgDecoder?.Dispose();
            hlgDecoder = null;
            hlgConfiguration = [];
            needsKeyframe = true;
            return;
        }

        if (packetType is not (1 or 3) || hlgConfiguration.Length == 0 || (needsKeyframe && !keyframe))
            return;
        int offset = 0;
        if (packetType == 1)
        {
            if (data.Length <= 3)
                throw new InvalidDataException("Incomplete HEVC coded frame.");
            offset = RtmpChunks.Read24(data) << 8 >> 8;
            data = data[3..];
        }
        if (data.IsEmpty)
            return;
        using var annexB = ReadLengthPrefixedPicture(data, needsKeyframe ? configuration : []);
        TimeSpan dts = Timestamp(stamp);
        hlgDecoder ??= PlaybackCodecs.CreateHlgDecoder(VideoStreamCodec.HevcAnnexB, QueueHlgVideo);
        hlgDecoder.Push(annexB.GetBuffer().AsSpan(0, (int)annexB.Length), dts + TimeSpan.FromMilliseconds(offset), dts);
        needsKeyframe = false;
    }

#endif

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
        data = data[23..];
        using var annexB = new MemoryStream();
        for (int i = 0; i < arrays; i++)
        {
            if (data.Length < 3)
                throw new InvalidDataException("Incomplete HEVC parameter array.");
            int count = BinaryPrimitives.ReadUInt16BigEndian(data[1..]);
            data = data[3..];
            for (int j = 0; j < count; j++)
            {
                if (data.Length < 2)
                    throw new InvalidDataException("Incomplete HEVC parameter set.");
                int length = BinaryPrimitives.ReadUInt16BigEndian(data);
                data = data[2..];
                WriteNal(annexB, ref data, length);
            }
        }
        configuration = annexB.ToArray();
        lengthSize = nalLengthSize;
    }

    private void ResetEnhancedVideo()
    {
        hevc?.Dispose();
        hevc = null;
        enhancedVideo?.Dispose();
        enhancedVideo = null;
        needsKeyframe = true;
    }

    internal void Drain(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        avc?.Drain(cancellationToken);
        hevc?.Drain(cancellationToken);
#if WINDOWS
        // EOF and closeStream can arrive without a video SequenceEnd. An explicit
        // SequenceEnd already drained and cleared the default Main10 decoder.
        hlgDecoder?.Drain(cancellationToken);
#endif
        enhancedVideo?.Drain(cancellationToken);
    }

    private void ReadConfiguration(ReadOnlySpan<byte> data)
    {
        if (data.SequenceEqual(avcRecord))
            return;
        if (data.Length < 7 || data[0] != 1)
            throw new InvalidDataException("Invalid AVC decoder configuration.");
        if (!needsKeyframe)
        {
            avc?.Dispose();
            avc = null;
            playback.Clear();
        }
        needsKeyframe = true;
        avcRecord = data.ToArray();
        lengthSize = (data[4] & 3) + 1;
        int sps = data[5] & 31;
        data = data[6..];
        using var annexB = new MemoryStream();
        for (int group = 0, count = sps; group < 2; group++)
        {
            for (int i = 0; i < count; i++)
            {
                if (data.Length < 2)
                    throw new InvalidDataException("Incomplete AVC parameter set.");
                int length = BinaryPrimitives.ReadUInt16BigEndian(data);
                data = data[2..];
                WriteNal(annexB, ref data, length);
            }
            if (group == 0)
            {
                if (data.IsEmpty)
                    throw new InvalidDataException("Missing AVC picture parameter sets.");
                count = data[0];
                data = data[1..];
            }
        }
        configuration = annexB.ToArray();
    }

    private void DecodeAvc(int packetType, bool keyframe, int offset, ReadOnlySpan<byte> data, MediaStamp stamp)
    {
        if (packetType == 0)
        {
            ReadConfiguration(data);
            return;
        }
        if (lengthSize == 0) return;
        if (packetType == 2)
        {
            avc?.Drain(Cancellation);
            avc?.Reset();
            avcRecord = [];
            lengthSize = 0;
            needsKeyframe = true;
            return;
        }
        if (packetType is not (1 or 3) || needsKeyframe && !keyframe)
            return;

        using var annexB = ReadLengthPrefixedPicture(data, needsKeyframe ? configuration : []);
        if (annexB.Length == 0)
            return;
        TimeSpan dts = Timestamp(stamp);
        TimeSpan pts = dts + TimeSpan.FromMilliseconds(offset);
        var accessUnit = annexB.GetBuffer().AsSpan(0, (int)annexB.Length);
        avc ??= PlaybackCodecs.CreateDecoder(VideoStreamCodec.H264AnnexB, playback.QueueVideo);
        avc.Push(accessUnit, pts, dts);
        needsKeyframe = false;
    }

    private VideoCodecRegistry PlaybackCodecs => videoCodecs ?? VideoCodecRegistry.Shared;

    private void QueueHlgVideo(HaishinKit.Mixer.Screens.ScreenFrame frame, TimeSpan position, TimeSpan duration)
    {
        long pixels = (long)frame.Width * frame.Height;
        if (frame.Format != HaishinKit.Mixer.Video.VideoLayerFormat.P010HlgBt2020 ||
            frame.Width <= 0 || frame.Height <= 0 || ((frame.Width | frame.Height) & 1) != 0 ||
            pixels > int.MaxValue / 3 || frame.Pixels.Length != pixels * 3)
            throw new InvalidDataException("The selected HLG decoder must output packed BT.2020 HLG P010.");
        QueueVideo(frame, position, duration);
    }

    private void QueueEnhancedVideo(HaishinKit.Mixer.Screens.ScreenFrame frame, TimeSpan position, TimeSpan duration)
    {
        // VP8 color metadata lives in vpcC, rather than the compressed picture.
        if (enhancedCodec == "vp08" && vp8Color is { } color && (color.FullRange || color.Bt709))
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

    private MemoryStream ReadLengthPrefixedPicture(ReadOnlySpan<byte> data, ReadOnlySpan<byte> prefix)
    {
        var annexB = new MemoryStream();
        annexB.Write(prefix);
        while (!data.IsEmpty)
        {
            if (data.Length < lengthSize)
                throw new InvalidDataException("Incomplete video NAL length.");
            uint length = 0;
            for (int i = 0; i < lengthSize; i++)
                length = (length << 8) | data[i];
            data = data[lengthSize..];
            if (length > int.MaxValue)
                throw new InvalidDataException("Invalid video NAL length.");
            WriteNal(annexB, ref data, (int)length);
        }
        return annexB;
    }

    private static void WriteNal(Stream output, ref ReadOnlySpan<byte> data, int length)
    {
        if (length <= 0 || length > data.Length)
            throw new InvalidDataException("Invalid video NAL length.");
        output.Write([0, 0, 0, 1]);
        output.Write(data[..length]);
        data = data[length..];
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
        playback.MapObserverTimestamp = null;
        using (avc)
        using (opus)
        using (audioDecoder)
#if WINDOWS
        using (hlgDecoder)
#endif
        {
            ResetEnhancedVideo();
        }
    }
}
