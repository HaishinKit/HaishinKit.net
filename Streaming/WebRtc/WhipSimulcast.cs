using System.Security.Cryptography;
using System.Text;
using HaishinKit.Codecs;
using static System.Buffers.Binary.BinaryPrimitives;

namespace HaishinKit.Streaming.WebRtc;

/// <summary>One send-only video transceiver. Each encoding has its own RTP and RTCP state.</summary>
internal sealed class WhipSimulcast
{
    private const string Mid = "urn:ietf:params:rtp-hdrext:sdes:mid";
    private const string Rid = "urn:ietf:params:rtp-hdrext:sdes:rtp-stream-id";
    private readonly Dictionary<byte, EncodingState> layers = [];
    private readonly string streamId;
    private (long UtcTicks, uint Rtp)? clockOrigin;

    // Every RID represents the same media clock. Sampling the last picture's PTS
    // separately for each report would turn encoder latency into a clock offset.
    private (long UtcTicks, uint Rtp) ReportTime(uint firstTimestamp)
    {
        long now = DateTime.UtcNow.Ticks - DateTime.UnixEpoch.Ticks;
        var origin = clockOrigin ??= (now, firstTimestamp);
        long elapsed = now - origin.UtcTicks;
        return (now, unchecked(origin.Rtp + (uint)((Int128)elapsed * 90_000 / TimeSpan.TicksPerSecond)));
    }

    public int Profile { get; private set; }

    public WhipSimulcast(StreamPublishFormat format, WhipMediaTracks tracks, string streamId, H264Parameters primary,
        IReadOnlyDictionary<byte, Func<byte[]>>? probes, CancellationToken cancellation)
    {
        if (!tracks.HasFlag(WhipMediaTracks.Video) || format.AdditionalAudioTracks.Count != 0 ||
            format.AdditionalVideoTracks.Any(t => t.SimulcastOf != 0))
            throw new NotSupportedException("WHIP supports only one audio and one video source. Use SimulcastOf = 0 for video renditions.");

        this.streamId = streamId;
        Add(0, format.Video, primary);
        foreach (var track in format.AdditionalVideoTracks)
        {
            var parameters = new H264Parameters();
            parameters.Read(track.Format.DecoderConfiguration);
            if (!parameters.Complete && probes?.TryGetValue(track.TrackId, out var probe) == true)
            {
                cancellation.ThrowIfCancellationRequested();
                parameters.Read(probe());
                cancellation.ThrowIfCancellationRequested();
            }
            Add(track.TrackId, track.Format, parameters);
        }

        void Add(byte id, VideoStreamFormat video, H264Parameters parameters)
        {
            if (video.Codec != VideoStreamCodec.H264AnnexB || video.MaxBFrames != 0 || !parameters.Complete)
                throw new NotSupportedException("WHIP simulcast requires H.264 Annex B SPS/PPS and no B-frames on each encoding.");
            // One payload type must cover the highest level of every encoder.
            if (id == 0 || WebRtcSdp.SupportsH264Profile(parameters.Profile, Profile))
                Profile = parameters.Profile;
            else if (!WebRtcSdp.SupportsH264Profile(Profile, parameters.Profile))
                throw new NotSupportedException("WHIP simulcast requires compatible H.264 profiles.");
            uint ssrc;
            do { ssrc = (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue); }
            while (layers.Values.Any(layer => layer.Ssrc == ssrc));
            layers.Add(id, new EncodingState($"v{id}", ssrc, streamId, parameters));
        }
    }

    // Keep local SSRCs in libdatachannel's routing table for inbound RTCP feedback.
    public string Sources => string.Concat(layers.Values.Select(layer =>
        $"a=ssrc:{layer.Ssrc} cname:{streamId}\r\na=ssrc:{layer.Ssrc} msid:{streamId} video\r\n"));

    public IEnumerable<string> OfferAttributes()
    {
        yield return $"a=extmap:1 {Mid}";
        yield return $"a=extmap:2 {Rid}";
        foreach (var layer in layers.Values)
            yield return $"a=rid:{layer.Id} send";
        yield return "a=simulcast:send " + string.Join(';', layers.Values.Select(layer => layer.Id));
    }

    public void ValidateAnswer(string[] video)
    {
        // The caller configured a fixed set of renditions. Do not silently discard a
        // layer, transmit a removed/paused RID, or accept unimplemented restrictions.
        var expected = layers.Values.Select(layer => layer.Id).ToHashSet(StringComparer.Ordinal);
        var declarations = new HashSet<string>(StringComparer.Ordinal);
        bool mid = false, rid = false, accepted = false;
        foreach (string line in video)
        {
            string[] fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (line.StartsWith("a=extmap:", StringComparison.Ordinal))
            {
                string[] map = fields[0][9..].Split('/');
                if (map[0] is not ("1" or "2")) continue;
                if (fields.Length != 2 || map.Length > 2 || map.Length == 2 && map[1] is not ("recvonly" or "sendrecv") ||
                    (map[0] == "1" ? mid || fields[1] != Mid : rid || fields[1] != Rid))
                    throw new IOException("The WHIP endpoint changed the MID or RID header extension mapping.");
                if (map[0] == "1") mid = true;
                else rid = true;
            }
            else if (line.StartsWith("a=rid:", StringComparison.Ordinal))
            {
                if (fields.Length is < 2 or > 3 || fields[1] != "recv" || fields.Length == 3 && fields[2] != "pt=96" ||
                    !declarations.Add(fields[0][6..]))
                    throw new IOException("The WHIP endpoint returned an unsupported RID declaration.");
            }
            else if (line.StartsWith("a=simulcast:", StringComparison.Ordinal))
            {
                var ids = fields.Length == 2 ? fields[1].Split(';') : [];
                if (accepted || fields[0] != "a=simulcast:recv" || ids.Length != expected.Count || !expected.SetEquals(ids))
                    throw new IOException("The WHIP endpoint did not accept every active simulcast encoding.");
                accepted = true;
            }
        }
        if (!accepted || !mid || !rid || !expected.SetEquals(declarations))
            throw new IOException("The WHIP endpoint did not negotiate simulcast with MID and every offered RID.");
    }

    public int Send(StreamSample sample, uint timestamp, Action<ReadOnlySpan<byte>> send)
    {
        if (!layers.TryGetValue(sample.TrackId, out var layer))
            throw new ArgumentException("Unknown WHIP simulcast track.", nameof(sample));
        return layer.Send(sample.Data, timestamp, this, send);
    }

    // libdatachannel's C packetizer binds one SSRC to one track. Send already
    // packetized RTP/RTCP on the raw track instead, leaving DTLS/SRTP to the peer.
    private sealed class EncodingState
    {
        public readonly string Id;
        public readonly uint Ssrc;
        private readonly H264Parameters parameters;
        private readonly byte[] header, report;
        private ushort sequence = (ushort)RandomNumberGenerator.GetInt32(65536);
        private uint packetCount, octetCount;
        private long lastReport;

        public EncodingState(string id, uint ssrc, string cname, H264Parameters parameters)
        {
            Id = id;
            Ssrc = ssrc;
            this.parameters = parameters;
            // RFC 8285 one-byte extensions, padded to a whole number of 32-bit words.
            header = new byte[16 + ((7 + id.Length + 3) & ~3)];
            header[0] = 0x90;
            WriteUInt32BigEndian(header.AsSpan(8), ssrc);
            WriteUInt16BigEndian(header.AsSpan(12), 0xbede);
            WriteUInt16BigEndian(header.AsSpan(14), (ushort)((header.Length - 16) / 4));
            header[16] = 0x14;
            "video"u8.CopyTo(header.AsSpan(17));
            header[22] = (byte)(0x20 | (id.Length - 1));
            Encoding.ASCII.GetBytes(id, header.AsSpan(23));

            // Compound SR + SDES. SDES must carry CNAME, MID and RtpStreamId.
            int sdesLength = (8 + 2 + cname.Length + 7 + 2 + id.Length + 1 + 3) & ~3;
            report = new byte[28 + sdesLength];
            WriteUInt32BigEndian(report, 0x80c80006);
            WriteUInt32BigEndian(report.AsSpan(4), ssrc);
            var sdes = report.AsSpan(28);
            sdes[0] = 0x81;
            sdes[1] = 202;
            WriteUInt16BigEndian(sdes[2..], (ushort)(sdesLength / 4 - 1));
            WriteUInt32BigEndian(sdes[4..], ssrc);
            sdes[8] = 1;
            sdes[9] = (byte)cname.Length;
            Encoding.ASCII.GetBytes(cname, sdes[10..]);
            sdes = sdes[(10 + cname.Length)..];
            "\x0f\x05video"u8.CopyTo(sdes);
            sdes[7] = 12;
            sdes[8] = (byte)id.Length;
            Encoding.ASCII.GetBytes(id, sdes[9..]);
        }

        public int Send(ReadOnlyMemory<byte> data, uint timestamp, WhipSimulcast session, Action<ReadOnlySpan<byte>> send)
        {
            bool idr = parameters.Read(data);
            if (!parameters.Complete || !WebRtcSdp.SupportsH264Profile(session.Profile, parameters.Profile))
                throw new NotSupportedException("The live H.264 encoding is incompatible with the WHIP simulcast offer.");

            // Hold one NAL until we know whether it ends the access unit.
            ReadOnlySpan<byte> pending = default;
            int bytes = 0;
            foreach (var unit in AnnexB.Enumerate(data))
            {
                if ((unit.Span[0] & 31) is 7 or 8) continue;
                if (!pending.IsEmpty)
                    SendNal(pending, timestamp, false, send);
                else if (idr)
                {
                    SendNal(parameters.Sps.AsSpan(4), timestamp, false, send);
                    SendNal(parameters.Pps.AsSpan(4), timestamp, false, send);
                    bytes += parameters.Sps.Length + parameters.Pps.Length;
                }
                bytes += unit.Length + 4;
                pending = unit.Span;
            }
            if (pending.IsEmpty) return 0;
            SendNal(pending, timestamp, true, send);

            long now = Environment.TickCount64;
            if (lastReport == 0 || now - lastReport >= 1000)
            {
                var (ticks, reportTimestamp) = session.ReportTime(timestamp);
                WriteUInt32BigEndian(report.AsSpan(8), unchecked((uint)(ticks / TimeSpan.TicksPerSecond + 2208988800L)));
                WriteUInt32BigEndian(report.AsSpan(12), (uint)(((ticks % TimeSpan.TicksPerSecond) << 32) / TimeSpan.TicksPerSecond));
                WriteUInt32BigEndian(report.AsSpan(16), reportTimestamp);
                WriteUInt32BigEndian(report.AsSpan(20), packetCount);
                WriteUInt32BigEndian(report.AsSpan(24), octetCount);
                send(report);
                lastReport = now;
            }
            return bytes;
        }

        private void SendNal(ReadOnlySpan<byte> nal, uint timestamp, bool marker, Action<ReadOnlySpan<byte>> send)
        {
            Span<byte> packet = stackalloc byte[1150];
            header.CopyTo(packet);
            WriteUInt32BigEndian(packet[4..], timestamp);
            Span<byte> payload = packet[header.Length..];
            bool fragment = nal.Length > payload.Length;
            byte type = nal[0];
            if (fragment) nal = nal[1..];
            bool first = true;
            do
            {
                int size = Math.Min(nal.Length, payload.Length - (fragment ? 2 : 0));
                bool last = size == nal.Length;
                packet[1] = (byte)(96 | (marker && last ? 0x80 : 0));
                WriteUInt16BigEndian(packet[2..], sequence++);
                if (fragment)
                {
                    // RFC 6184 FU-A
                    payload[0] = (byte)((type & 0xe0) | 28);
                    payload[1] = (byte)((type & 31) | (first ? 0x80 : 0) | (last ? 0x40 : 0));
                }
                nal[..size].CopyTo(payload[(fragment ? 2 : 0)..]);
                nal = nal[size..];
                first = false;
                int length = size + (fragment ? 2 : 0);
                send(packet[..(header.Length + length)]);
                packetCount++;
                octetCount += (uint)length;
            } while (!nal.IsEmpty);
        }
    }
}
