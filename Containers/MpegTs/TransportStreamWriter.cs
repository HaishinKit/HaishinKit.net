using System.Buffers.Binary;
using HaishinKit.Codecs;
using HaishinKit.Streaming;

namespace HaishinKit.Containers.MpegTs;

// Single-program MPEG-TS for Annex B video and AAC-LC or Opus.
internal sealed class TransportStreamWriter
{
    internal const int BatchBytes = 7 * 188;
    private const int Pmt = 0x1000, Video = 0x100, Audio = 0x101;
    private readonly Action<ReadOnlySpan<byte>> write;
    private readonly Action<CancellationToken> flush;
    private readonly byte[] message = new byte[BatchBytes];
    private readonly byte[] counters = new byte[8192];
    private readonly byte[] pat = [0, 0, 0xb0, 13, 0, 1, 0xc1, 0, 0, 0, 1, 0xf0, 0, 0, 0, 0, 0];
    private readonly byte[] pmt;
    private readonly Dictionary<byte, VideoTrack> videoTracks = [];
    private readonly Dictionary<byte, AudioTrack> audioTracks = [];
    private readonly Lock gate = new();
    private int buffered;
    private long previousTables = long.MinValue;

    private sealed class VideoTrack(int pid, VideoStreamFormat format)
    {
        public int Pid { get; } = pid;
        public byte[] Header { get; set; } = format.DecoderConfiguration.ToArray();
        public byte StreamType { get; } = format.Codec switch
        {
            VideoStreamCodec.H264AnnexB => 0x1b,
            VideoStreamCodec.HevcAnnexB => 0x24,
            _ => throw new NotSupportedException("MPEG-TS requires Annex B video.")
        };
    }

    private sealed class AudioTrack
    {
        public int Pid { get; }
        public int Frequency { get; }
        public int Channels { get; }
        public bool UseOpus { get; }
        public int OpusPreSkip;

        public AudioTrack(int pid, AudioStreamFormat format)
        {
            Pid = pid;
            ReadOnlySpan<byte> config = format.DecoderConfiguration.Span;
            UseOpus = format.Codec == AudioStreamCodec.Opus;
            if (UseOpus)
            {
                Channels = format.Channels;
                if (format.SampleRate != 48_000 || Channels is < 1 or > 2 ||
                    config.Length != 19 || !config[..8].SequenceEqual("OpusHead"u8) ||
                    config[8] != 1 || config[9] != Channels || config[18] != 0)
                    throw new NotSupportedException("MPEG-TS requires mono or stereo Opus with channel mapping family 0.");
                if (BinaryPrimitives.ReadInt16LittleEndian(config[16..]) != 0)
                    throw new NotSupportedException("MPEG-TS does not support nonzero Opus output gain.");
                OpusPreSkip = BinaryPrimitives.ReadUInt16LittleEndian(config[10..]);
            }
            else
            {
                if (format.Codec != AudioStreamCodec.AacRaw || config.Length < 2 || config[0] >> 3 != 2)
                    throw new NotSupportedException("MPEG-TS requires AAC-LC.");
                Frequency = ((config[0] & 7) << 1) | (config[1] >> 7);
                Channels = (config[1] >> 3) & 15;
                if (Frequency >= 13 || Channels is < 1 or > 7)
                    throw new NotSupportedException("Unsupported AAC AudioSpecificConfig.");
            }
        }
    }

    internal TransportStreamWriter(Action<ReadOnlySpan<byte>> write, Action<CancellationToken> flush, StreamPublishFormat format)
    {
        this.write = write;
        this.flush = flush;
        format.ValidateTracks();
        bool multitrack = format.IsMultitrack;
        // One program, PCR on primary video. Keep single-track PAT/PMT byte-compatible.
        List<byte> table = [0, 2, 0xb0, 0, 0, 1, 0xc1, 0, 0, 0xe1, 0, 0xf0, 0];
        AddVideo(0, format.Video);
        AddAudio(0, format.Audio, null);
        foreach (var track in format.AdditionalVideoTracks)
            AddVideo(track.TrackId, track.Format);
        foreach (var track in format.AdditionalAudioTracks)
            AddAudio(track.TrackId, track.Format, track.Language);
        table.AddRange([0, 0, 0, 0]); // CRC
        int length = table.Count - 4;
        if (length > 1021)
            throw new NotSupportedException("MPEG-TS tracks and descriptors exceed one program map section.");
        table[2] = (byte)(0xb0 | length >> 8);
        table[3] = (byte)length;
        pmt = table.ToArray();

        void AddVideo(byte id, VideoStreamFormat video)
        {
            if (multitrack && video.MaxBFrames != 0)
                throw new NotSupportedException("Multitrack MPEG-TS does not support B-frame reordering.");
            var track = new VideoTrack(Video + 2 * id, video);
            videoTracks.Add(id, track);
            AddStream(id, track.StreamType, track.Pid, 0, null);
        }

        void AddAudio(byte id, AudioStreamFormat audio, string? language)
        {
            var track = new AudioTrack(Audio + 2 * id, audio);
            audioTracks.Add(id, track);
            AddStream(id, track.UseOpus ? (byte)0x06 : (byte)0x0f, track.Pid, track.UseOpus ? track.Channels : 0, language);
        }

        void AddStream(byte id, byte type, int pid, int opusChannels, string? language)
        {
            table.AddRange([type, (byte)(0xe0 | pid >> 8), (byte)pid, 0xf0, 0]);
            int start = table.Count;
            if (opusChannels != 0)
                table.AddRange([0x05, 4, .. "Opus"u8, 0x7f, 2, 0x80, (byte)opusChannels]);
            if (language != null)
                table.AddRange([0x0a, 4, (byte)language[0], (byte)language[1], (byte)language[2], 0]);
            if (multitrack)
                table.AddRange([0x80, 5, .. "HKMT"u8, id]);
            table[start - 1] = (byte)(table.Count - start);
        }
    }

    public bool WriteVideo(StreamSample sample, CancellationToken cancellation)
    {
        lock (gate)
        {
            if (!videoTracks.TryGetValue(sample.TrackId, out var track))
                throw new ArgumentException($"Unknown MPEG-TS video track {sample.TrackId}.", nameof(sample));
            WriteVideoUnit(track, sample, cancellation);
            return true;
        }
    }

    private void WriteVideoUnit(VideoTrack track, StreamSample sample, CancellationToken cancellation)
    {
        var units = AnnexB.Enumerate(sample.Data);
        if (!units.MoveNext())
            throw new InvalidDataException("Expected Annex B video.");
        long dts = Clock(sample.DecodeTime ?? sample.PresentationTime);
        WriteTables(dts, cancellation);
        ReadOnlySpan<byte> data = sample.Data.Span;
        ReadOnlySpan<byte> prefix = track.Header;
        if (track.StreamType == 0x1b)
        {
            ReadOnlySpan<byte> first = units.Current.Span;
            if ((first[0] & 31) == 9)
            {
                if (track.Header.Length != 0)
                {
                    data.Overlaps(first, out int offset);
                    int endOfAud = offset + first.Length;
                    prefix = (byte[])[.. data[..endOfAud], .. track.Header];
                    data = data[endOfAud..];
                }
            }
            else
            {
                ReadOnlySpan<byte> aud = [0, 0, 0, 1, 9, 0xf0];
                prefix = track.Header.Length == 0 ? aud : (byte[])[.. aud, .. track.Header];
            }
        }
        track.Header = [];
        WritePes(track.Pid, 0xe0, prefix, data, Clock(sample.PresentationTime), dts, cancellation);
    }

    public void WriteAudio(StreamSample sample, CancellationToken cancellation)
    {
        lock (gate)
        {
            if (!audioTracks.TryGetValue(sample.TrackId, out var track))
                throw new ArgumentException($"Unknown MPEG-TS audio track {sample.TrackId}.", nameof(sample));
            WriteAudioUnit(track, sample, cancellation);
        }
    }

    private void WriteAudioUnit(AudioTrack track, StreamSample sample, CancellationToken cancellation)
    {
        long pts = Clock(sample.PresentationTime);
        if (track.UseOpus)
        {
            // At most 240 lacing bytes, 3 fixed bytes and two 16-bit trims.
            Span<byte> header = stackalloc byte[247];
            int headerLength = WriteOpusHeader(track, header, sample.Data.Span, sample.EndTrimSamples);
            WriteTables(pts, cancellation);
            WritePes(track.Pid, 0xbd, header[..headerLength], sample.Data.Span, pts, pts, cancellation);
            return;
        }

        int length = checked(sample.Data.Length + 7);
        if (length > 8191)
            throw new InvalidDataException("AAC frame exceeds the ADTS size limit.");
        ReadOnlySpan<byte> adts = [0xff, 0xf1, (byte)(0x40 | track.Frequency << 2 | track.Channels >> 2),
            (byte)((track.Channels & 3) << 6 | length >> 11), (byte)(length >> 3),
            (byte)((length & 7) << 5 | 31), 0xfc];
        WriteTables(pts, cancellation);
        WritePes(track.Pid, 0xc0, adts, sample.Data.Span, pts, pts, cancellation);
    }

    private static int WriteOpusHeader(AudioTrack track, Span<byte> accessUnit, ReadOnlySpan<byte> packet, int endTrim)
    {
        if (packet.IsEmpty || packet.Length > 61_440)
            throw new InvalidDataException("Invalid Opus packet size.");

        int config = packet[0] >> 3;
        int frameSamples = config >= 16 ? 120 << (config & 3)
            : config >= 12 ? 480 << (config & 1)
            : (config & 3) == 3 ? 2880 : 480 << (config & 3);
        int frameCount = (packet[0] & 3) switch
        {
            0 => 1,
            1 or 2 => 2,
            _ => packet.Length > 1 ? packet[1] & 63 : 0
        };
        int samples = frameSamples * frameCount;
        if (samples is 0 or > 5760)
            throw new InvalidDataException("Invalid Opus packet duration.");

        int startTrim = Math.Min(track.OpusPreSkip, samples);
        if (endTrim < 0 || endTrim > samples - startTrim)
            throw new InvalidDataException("Opus trim exceeds the packet duration.");
        int headerLength = 3 + packet.Length / 255 + (startTrim > 0 ? 2 : 0) + (endTrim > 0 ? 2 : 0);
        accessUnit[0] = 0x7f;
        accessUnit[1] = (byte)(0xe0 | (startTrim > 0 ? 0x10 : 0) | (endTrim > 0 ? 0x08 : 0));
        int offset = 2;
        int remaining = packet.Length;
        while (remaining >= 255)
        {
            accessUnit[offset++] = 255;
            remaining -= 255;
        }
        accessUnit[offset++] = (byte)remaining;
        if (startTrim > 0)
        {
            BinaryPrimitives.WriteUInt16BigEndian(accessUnit[offset..], (ushort)startTrim);
            offset += 2;
            track.OpusPreSkip -= startTrim;
        }
        if (endTrim > 0)
            BinaryPrimitives.WriteUInt16BigEndian(accessUnit[offset..], (ushort)endTrim);
        return headerLength;
    }

    private void WriteTables(long time, CancellationToken cancellation)
    {
        if (previousTables != long.MinValue && time - previousTables < 9000)
            return;
        WriteSection(0, pat, cancellation);
        WriteSection(Pmt, pmt, cancellation);
        previousTables = time;
    }

    private static long Clock(TimeSpan time) => (long)((Int128)time.Ticks * 90000 / TimeSpan.TicksPerSecond) + 90000;

    private void WritePes(int pid, byte kind, ReadOnlySpan<byte> prefix, ReadOnlySpan<byte> data,
        long pts, long dts, CancellationToken cancellation)
    {
        bool separate = pts != dts;
        int timing = separate ? 10 : 5;
        Span<byte> pes = stackalloc byte[9 + timing];
        pes[0] = pes[1] = 0;
        pes[2] = 1;
        pes[3] = kind;
        BinaryPrimitives.WriteUInt16BigEndian(pes[4..], kind == 0xe0 ? (ushort)0 :
            checked((ushort)(pes.Length - 6 + prefix.Length + data.Length)));
        pes[6] = 0x84;
        pes[7] = separate ? (byte)0xc0 : (byte)0x80;
        pes[8] = (byte)timing;
        WriteTimestamp(pes[9..], pts, separate ? 3 : 2);
        if (separate)
            WriteTimestamp(pes[14..], dts, 1);
        Packetize(pid, data, pid == Video ? Math.Max(0, dts - 9000) : null, cancellation, pes, prefix);
    }

    private static void WriteTimestamp(Span<byte> data, long time, int prefix)
    {
        data[0] = (byte)(prefix << 4 | (int)(time >> 29) & 14 | 1);
        data[1] = (byte)(time >> 22);
        data[2] = (byte)((time >> 14) | 1);
        data[3] = (byte)(time >> 7);
        data[4] = (byte)((time << 1) | 1);
    }

    private void WriteSection(int pid, byte[] section, CancellationToken cancellation)
    {
        uint crc = uint.MaxValue;
        foreach (byte value in section.AsSpan(1, section.Length - 5))
        {
            crc ^= (uint)value << 24;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc << 1) ^ ((crc & 0x80000000) == 0 ? 0u : 0x04c11db7u);
        }
        BinaryPrimitives.WriteUInt32BigEndian(section.AsSpan(section.Length - 4), crc);
        Packetize(pid, section, null, cancellation);
    }

    // Copy the PES header, codec prefix and sample directly into the TS packets.
    private void Packetize(int pid, ReadOnlySpan<byte> data, long? pcr, CancellationToken cancellation,
        ReadOnlySpan<byte> header = default, ReadOnlySpan<byte> prefix = default)
    {
        bool first = true;
        int remaining = checked(header.Length + prefix.Length + data.Length);
        while (remaining > 0)
        {
            Span<byte> packet = message.AsSpan(buffered, 188);
            packet.Fill(0xff);
            packet[0] = 0x47;
            packet[1] = (byte)((first ? 0x40 : 0) | (pid >> 8));
            packet[2] = (byte)pid;
            int count = Math.Min(remaining, pcr.HasValue ? 176 : 184);
            int adaptation = 184 - count;
            packet[3] = (byte)((adaptation == 0 ? 0x10 : 0x30) | (counters[pid]++ & 15));
            if (adaptation > 0)
                packet[4] = (byte)(adaptation - 1);
            if (adaptation > 1)
                packet[5] = pcr.HasValue ? (byte)0x10 : (byte)0;
            if (pcr is long value)
            {
                BinaryPrimitives.WriteUInt32BigEndian(packet[6..], (uint)(value >> 1));
                packet[10] = (byte)((value & 1) << 7 | 0x7e);
                packet[11] = 0;
            }
            var payload = packet[(4 + adaptation)..];
            if (first && !header.IsEmpty)
            {
                header.CopyTo(payload); // PES headers are always smaller than the first packet.
                payload = payload[header.Length..];
            }
            if (!prefix.IsEmpty)
            {
                int take = Math.Min(prefix.Length, payload.Length);
                prefix[..take].CopyTo(payload);
                prefix = prefix[take..];
                payload = payload[take..];
            }
            data[..payload.Length].CopyTo(payload);
            data = data[payload.Length..];
            remaining -= count;
            pcr = null;
            first = false;
            buffered += 188;
            if (buffered == message.Length)
                Send(cancellation);
        }
    }

    private void Send(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        try
        {
            write(message.AsSpan(0, buffered));
        }
        catch (IOException error) when (cancellation.IsCancellationRequested)
        {
            throw new OperationCanceledException(error.Message, error, cancellation);
        }
        buffered = 0;
    }

    public void Flush(CancellationToken cancellation)
    {
        lock (gate)
        {
            if (buffered > 0)
                Send(cancellation);
            flush(cancellation);
        }
    }
}
