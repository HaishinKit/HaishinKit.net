using System.Buffers.Binary;

namespace HaishinKit.Containers.MpegTs;

// Reads one timestamped MPEG-TS program from a file or a live input.
internal sealed class TransportStreamReader(byte? videoTrackId = null, byte? audioTrackId = null)
{
    private const long ClockRate = 90000;
    private const long ClockCycle = 1L << 33;
    private readonly byte[] packet = new byte[188];
    private int filled;
    private int programMap = -1;
    private readonly Section pat = new();
    private readonly Section pmt = new();
    private readonly Pes video = new();
    private readonly Pes audio = new();
    private long? epoch;
    private long latestPts;
    public event Action? TimelineReset;
    public byte VideoType { get; private set; }
    internal int VideoGeneration { get; private set; }
    // Playback can collect parameter sets from untimed PES without exposing them to the relay.
    internal bool IncludeUntimedAvc { get; init; }
    internal bool IncludeUntimedHevc { get; init; }
    internal bool PreserveRewoundVideoForOpus { get; init; }
    public byte AudioType { get; private set; }

    internal delegate void AccessUnit(bool isVideo, ReadOnlySpan<byte> data, TimeSpan? pts, TimeSpan? dts, bool discontinuity);

    public void Push(ReadOnlySpan<byte> data, AccessUnit output)
    {
        while (!data.IsEmpty)
        {
            int count = Math.Min(packet.Length - filled, data.Length);
            data[..count].CopyTo(packet.AsSpan(filled));
            filled += count;
            data = data[count..];
            if (filled == packet.Length)
            {
                ReadPacket(packet, output);
                filled = 0;
            }
        }
    }

    public void Finish(AccessUnit output)
    {
        if (video.Active && IsTruncatedVideo())
            DiscardVideo();
        Emit(video, true, output);
        Emit(audio, false, output);
        // A gap followed by no valid video PES cannot report its discontinuity
        // through output. Invalidate the old decoder before the receiver drains.
        if (video.Discontinuity && video.Sequence >= 0)
        {
            video.Discontinuity = false;
            VideoGeneration++;
        }
    }

    private bool IsTruncatedVideo()
    {
        // A length-delimited PES is emitted as soon as it is complete.
        if (video.Data.Length >= 6 && BinaryPrimitives.ReadUInt16BigEndian(video.Data.GetBuffer().AsSpan(4)) != 0)
            return true;
        // For an unbounded PES, only a partial, non-duplicate payload continuation
        // on the selected PID proves that the pending picture was cut short.
        return filled >= 4 && packet[0] == 0x47 && (packet[1] & 0x40) == 0 &&
            ((packet[1] & 31) << 8 | packet[2]) == video.Pid &&
            (packet[3] & 0x10) != 0 && (packet[3] & 15) != video.Sequence;
    }

    private void DiscardVideo()
    {
        video.Clear();
        video.Discontinuity = true;
    }

    private void ReadPacket(ReadOnlySpan<byte> ts, AccessUnit output)
    {
        if (ts[0] != 0x47)
            throw new InvalidDataException("Invalid 188-byte MPEG-TS framing.");
        int pid = (ts[1] & 31) << 8 | ts[2];
        if ((ts[1] & 0x80) != 0)
        {
            if (pid == video.Pid)
                DiscardVideo();
            return;
        }
        bool first = (ts[1] & 0x40) != 0;
        int position = (ts[3] & 0x20) == 0 ? 4 : 5 + ts[4];
        Pes? selected = pid == video.Pid ? video : pid == audio.Pid ? audio : null;
        bool marked = (ts[3] & 0x20) != 0 && ts[4] > 0 && (ts[5] & 0x80) != 0;
        if (selected is not null && marked)
            selected.WasMarked = true;
        if ((ts[3] & 0x10) == 0 || position >= ts.Length)
            return;
        ReadOnlySpan<byte> payload = ts[position..];
        if (pid == 0 || pid == programMap)
        {
            Section section = pid == 0 ? pat : pmt;
            section.Append(payload, first, ts[3] & 15, pid, ReadTable);
            return;
        }

        bool isVideo = pid == video.Pid;
        if (!isVideo && pid != audio.Pid)
            return;
        Pes stream = isVideo ? video : audio;
        int sequence = ts[3] & 15;
        if (sequence == stream.Sequence && !stream.WasMarked)
            return;
        if (stream.Sequence >= 0 && sequence != ((stream.Sequence + 1) & 15))
        {
            stream.Clear();
            stream.Discontinuity = true;
        }
        stream.Sequence = sequence;
        if (first)
        {
            Emit(stream, isVideo, output);
            stream.Marked |= stream.WasMarked;
            stream.WasMarked = false;
            stream.Active = true;
        }
        if (stream.Active)
        {
            if (stream.Data.Length + payload.Length > 8 * 1024 * 1024)
                throw new InvalidDataException("MPEG-TS access unit exceeds the receive limit.");
            stream.Data.Write(payload);
            ReadOnlySpan<byte> pending = stream.Data.GetBuffer().AsSpan(0, (int)stream.Data.Length);
            if (pending.Length >= 6 && BinaryPrimitives.ReadUInt16BigEndian(pending[4..]) is var length &&
                length != 0 && pending.Length >= 6 + length)
                Emit(stream, isVideo, output);
        }
    }

    private void ReadTable(int pid, ReadOnlySpan<byte> table)
    {
        int end = table.Length - 4;
        if (pid == 0 && table[0] == 0)
        {
            for (int i = 8; i + 4 <= end; i += 4)
            {
                if (BinaryPrimitives.ReadUInt16BigEndian(table[i..]) == 0)
                    continue;
                int map = (table[i + 2] & 31) << 8 | table[i + 3];
                if (map != programMap)
                {
                    programMap = map;
                    pmt.Reset();
                }
                return;
            }
        }
        else if (table[0] == 2 && end >= 12)
        {
            var selectedVideo = new Selection(videoTrackId, 0x1b);
            var selectedAudio = new Selection(audioTrackId, 0x0f);
            for (int i = 12 + ((table[10] & 15) << 8 | table[11]); i + 5 <= end;)
            {
                int track = (table[i + 1] & 31) << 8 | table[i + 2];
                byte type = table[i];
                int descriptorLength = (table[i + 3] & 15) << 8 | table[i + 4];
                if (i + 5 + descriptorLength > end)
                    return;
                var descriptors = table.Slice(i + 5, descriptorLength);
                if (type is 0x1b or 0x24)
                    selectedVideo.Consider(track, type, descriptors);
                else if (type == 0x0f || (type == 0x06 && IsOpus(descriptors)))
                    selectedAudio.Consider(track, type, descriptors);
                i += 5 + descriptorLength;
            }
            if (video.Pid != selectedVideo.Pid || VideoType != selectedVideo.Type)
                VideoGeneration++;
            video.SetPid(selectedVideo.Pid, VideoType != selectedVideo.Type);
            // A track can disappear and return before the next PES. Keep the
            // reset pending until the first packet of the new audio selection.
            audio.SetPid(selectedAudio.Pid, AudioType != selectedAudio.Type, preserveDiscontinuity: true);
            VideoType = selectedVideo.Type;
            AudioType = selectedAudio.Type;
        }
    }

    // File playback and the relay request no explicit selection and retain their
    // AVC/AAC preference. For SRT, explicit IDs take precedence over PMT order.
    private struct Selection(byte? requested, byte preferredType)
    {
        private int index;
        private bool tagged;
        public int Pid { get; private set; } = -1;
        public byte Type { get; private set; }

        public void Consider(int pid, byte type, ReadOnlySpan<byte> descriptors)
        {
            if (requested == null)
            {
                if (Pid >= 0 && (Type == preferredType || type != preferredType))
                    return;
            }
            else if (TrackId(descriptors) is byte id)
            {
                if (!tagged)
                {
                    tagged = true;
                    Pid = -1;
                    Type = 0;
                }
                if (id != requested)
                    return;
                if (Pid >= 0)
                    throw new InvalidDataException("Ambiguous MPEG-TS track ID.");
            }
            else if (tagged || index++ != requested)
                return;
            Pid = pid;
            Type = type;
        }

        private static byte? TrackId(ReadOnlySpan<byte> descriptors)
        {
            while (descriptors.Length >= 2 && descriptors[1] <= descriptors.Length - 2)
            {
                if (descriptors[0] == 0x80 && descriptors[1] == 5 && descriptors.Slice(2, 4).SequenceEqual("HKMT"u8))
                    return descriptors[6];
                descriptors = descriptors[(2 + descriptors[1])..];
            }
            return null;
        }
    }

    private static bool IsOpus(ReadOnlySpan<byte> descriptors)
    {
        bool registered = false;
        bool supported = true;
        while (descriptors.Length >= 2 && descriptors[1] <= descriptors.Length - 2)
        {
            var value = descriptors.Slice(2, descriptors[1]);
            if (descriptors[0] == 0x05 && value.StartsWith("Opus"u8))
                registered = true;
            if (descriptors[0] == 0x7f && value.Length >= 2 && value[0] == 0x80)
                supported = value[1] is 1 or 2 ||
                    (value[1] == 0x81 && value.Length >= 4 && value[2] is 1 or 2 && value[3] == 0);
            descriptors = descriptors[(2 + value.Length)..];
        }
        return registered && supported;
    }

    private void Emit(Pes stream, bool isVideo, AccessUnit output)
    {
        if (!stream.Active)
            return;
        ReadOnlySpan<byte> data = stream.Data.GetBuffer().AsSpan(0, (int)stream.Data.Length);
        if (data.Length >= 9 && data[0] == 0 && data[1] == 0 && data[2] == 1)
        {
            int length = BinaryPrimitives.ReadUInt16BigEndian(data[4..]);
            int end = length == 0 ? data.Length : 6 + length;
            int start = 9 + data[8];
            bool hasPts = (data[7] & 0x80) != 0;
            bool allowUntimed = !isVideo || (VideoType == 0x1b && IncludeUntimedAvc) ||
                (VideoType == 0x24 && IncludeUntimedHevc);
            if (start < end && end <= data.Length && (hasPts ? start >= 14 : allowUntimed))
            {
                TimeSpan? dts = null;
                TimeSpan? timestamp = hasPts ? ReadPts(stream, data, start, isVideo, out dts) : null;
                output(isVideo, data[start..end], timestamp, dts, stream.Discontinuity);
                stream.Discontinuity = false;
            }
        }
        stream.Clear();
    }

    // DTS avoids ordinary video reordering. Compare on the track's own clock,
    // allowing for wraparound and unmarked timestamp jitter.
    private static bool Rewound(Pes stream, long clock) =>
        stream.LastClock is { } previous && Delta(clock, previous) < (stream.Marked ? 0 : -2 * ClockRate);

    private bool PendingVideoRewound()
    {
        // An unbounded video PES may already contain the new segment's first
        // IDR when audio starts the new timeline. Keep it for normal assembly
        // only if its own timestamp independently crosses the same boundary.
        if (!video.Active || VideoType != 0x1b) return false;
        ReadOnlySpan<byte> data = video.Data.GetBuffer().AsSpan(0, (int)video.Data.Length);
        if (data.Length < 14 || data[0] != 0 || data[1] != 0 || data[2] != 1 ||
            (data[7] & 0x80) == 0 || data[8] < 5 || data.Length < 9 + data[8]) return false;
        bool hasDts = (data[7] & 0x40) != 0 && data[8] >= 10;
        return Rewound(video, Timestamp(hasDts ? data[14..] : data[9..]));
    }

    private TimeSpan ReadPts(Pes stream, ReadOnlySpan<byte> data, int headerEnd, bool isVideo, out TimeSpan? dts)
    {
        long pts = Timestamp(data[9..]);
        bool hasDts = isVideo && (data[7] & 0x40) != 0 && headerEnd >= 19;
        long decodeClock = hasDts ? Timestamp(data[14..]) : pts;
        bool rewound = Rewound(stream, decodeClock);
        stream.Marked = false;
        if (rewound)
        {
            epoch = null;
            Pes other = isVideo ? audio : video;
            if (isVideo || !PreserveRewoundVideoForOpus || AudioType != 0x06 || !PendingVideoRewound())
                other.Clear();
            video.LastClock = audio.LastClock = null;
            // An audio rewind before the first video packet did not interrupt
            // video. Preserve actual loss, including a damaged first packet.
            other.Discontinuity |= isVideo || other.Sequence >= 0;
            TimelineReset?.Invoke();
        }
        stream.LastClock = stream.LastClock is { } last
            ? last + Math.Max(0, Delta(decodeClock, last))
            : decodeClock;

        if (epoch is null)
            epoch = latestPts = pts;
        long unwrapped = latestPts + Delta(pts, latestPts);
        latestPts = Math.Max(latestPts, unwrapped);
        long position = unwrapped - epoch.Value;
        dts = hasDts ? ToTime(position + Delta(decodeClock, pts)) : null;
        return ToTime(position);
    }

    internal TimeSpan PresentationEpoch => epoch is long first ? ToTime(first) : TimeSpan.Zero;

    private static TimeSpan ToTime(long ticks) =>
        TimeSpan.FromTicks((long)((Int128)ticks * TimeSpan.TicksPerSecond / ClockRate));

    private static long Delta(long timestamp, long reference) =>
        ((timestamp - reference + ClockCycle / 2) & (ClockCycle - 1)) - ClockCycle / 2;

    private static long Timestamp(ReadOnlySpan<byte> data) =>
        ((long)(data[0] & 14) << 29) | ((long)data[1] << 22) |
        ((long)(data[2] & 254) << 14) | ((long)data[3] << 7) | (uint)(data[4] >> 1);

    private sealed class Section
    {
        private readonly byte[] buffer = new byte[1024];
        private int count;
        private int sequence = -1;
        private bool active;

        public delegate void TableHandler(int pid, ReadOnlySpan<byte> table);

        public void Append(ReadOnlySpan<byte> payload, bool first, int next, int pid, TableHandler output)
        {
            if (sequence == next)
                return;
            if (sequence >= 0 && next != ((sequence + 1) & 15))
                active = false;
            sequence = next;

            if (first)
            {
                int pointer = payload[0] + 1;
                if (pointer > payload.Length)
                {
                    active = false;
                    return;
                }
                if (active)
                    CopySection(payload[1..pointer], pid, output);
                payload = payload[pointer..];
                while (!payload.IsEmpty && payload[0] != 0xff)
                {
                    count = 0;
                    active = true;
                    payload = payload[CopySection(payload, pid, output)..];
                }
                return;
            }
            if (active)
                CopySection(payload, pid, output);
        }

        private int CopySection(ReadOnlySpan<byte> payload, int pid, TableHandler output)
        {
            int header = Math.Min(Math.Max(0, 3 - count), payload.Length);
            payload[..header].CopyTo(buffer.AsSpan(count));
            count += header;
            if (count < 3)
                return header;
            int length = 3 + ((buffer[1] & 15) << 8 | buffer[2]);
            if (length < 12 || length > buffer.Length)
            {
                active = false;
                return payload.Length;
            }
            int copied = Math.Min(payload.Length - header, length - count);
            payload.Slice(header, copied).CopyTo(buffer.AsSpan(count));
            count += copied;
            if (count == length)
            {
                active = false;
                output(pid, buffer.AsSpan(0, length));
            }
            return header + copied;
        }

        public void Reset()
        {
            active = false;
            sequence = -1;
        }
    }

    private sealed class Pes
    {
        public int Pid { get; private set; } = -1;
        public int Sequence { get; set; } = -1;
        public MemoryStream Data { get; } = new();
        public bool Active { get; set; }
        public bool Discontinuity { get; set; }
        public bool WasMarked { get; set; }
        public bool Marked { get; set; }
        public long? LastClock { get; set; }

        public void Clear()
        {
            Data.SetLength(0);
            Active = false;
        }

        public void SetPid(int value, bool codecChanged, bool preserveDiscontinuity = false)
        {
            if (Pid == value && !codecChanged)
                return;
            Clear();
            Sequence = -1;
            Discontinuity = Pid >= 0 || (preserveDiscontinuity && Discontinuity);
            LastClock = null;
            WasMarked = false;
            Marked = false;
            Pid = value;
        }
    }
}
