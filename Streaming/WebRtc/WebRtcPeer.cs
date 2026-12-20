using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using static HaishinKit.Streaming.WebRtc.DataChannel;

namespace HaishinKit.Streaming.WebRtc;

internal sealed class WebRtcPeer : IDisposable
{
    private static readonly ConcurrentDictionary<int, Action> KeyFrameRequests = new();

    // Native media handlers can finish a callback after their track has been removed.
    private static readonly PliCallback OnNativePli = (track, _) =>
    {
        if (KeyFrameRequests.TryGetValue(track, out var request))
            request();
    };

    private readonly TaskCompletionSource gathered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly StateCallback onGathering, onState;
    private readonly List<int> tracks = [];
    private readonly object trackGate = new();
    private readonly bool supportsRtpStatistics;
    private RtpCounters? audioCounters, videoCounters;
    private readonly int peer;
    private bool disposed;
    private bool duplex;
    private WhipSimulcast? simulcast;
    private string videoProfile = WebRtcSdp.DefaultH264Profile.ToString("x6");

    public Task Completion => completion.Task;

    public unsafe WebRtcPeer(IReadOnlyList<string> iceServers)
    {
        // Check the ABI before passing rtcConfiguration, whose layout changed in v0.25.
        (supportsRemb, supportsRtpStatistics, supportsPli) = VerifyLibrary();
        var pointers = new nint[iceServers.Count];
        try
        {
            for (int i = 0; i < pointers.Length; i++)
                pointers[i] = Marshal.StringToCoTaskMemUTF8(iceServers[i]);
            fixed (nint* servers = pointers)
                peer = Check(rtcCreatePeerConnection(new Configuration
                {
                    IceServers = (nint)servers,
                    IceServersCount = pointers.Length,
                    DisableAutoNegotiation = 1
                }), "create peer");
        }
        finally
        {
            foreach (nint pointer in pointers)
                Marshal.FreeCoTaskMem(pointer);
        }

        onGathering = (_, state, _) => { if (state == 2) gathered.TrySetResult(); };
        onState = (_, state, _) =>
        {
            if (state == 2)
                connected.TrySetResult();
            else if ((state is 4 or 5 || state == 3 && Volatile.Read(ref duplex)) && !Volatile.Read(ref disposed))
            {
                var error = new IOException("The WebRTC peer disconnected.");
                completion.TrySetException(error);
            }
        };

        try
        {
            Check(rtcSetGatheringStateChangeCallback(peer, onGathering), "register ICE callback");
            Check(rtcSetStateChangeCallback(peer, onState), "register connection callback");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private readonly bool supportsRemb;

    private readonly bool supportsPli;

    private static (bool Remb, bool RtpStatistics, bool Pli) VerifyLibrary()
    {
        if (!NativeLibrary.TryLoad("datachannel", typeof(WebRtcPeer).Assembly, null, out nint library))
            throw new IOException("libdatachannel v0.25.0 (datachannel.dll) could not be loaded.");
        try
        {
            if (!NativeLibrary.TryGetExport(library, "rtcSetLocalDescriptionEx", out _) ||
                !NativeLibrary.TryGetExport(library, "rtcSetH264Depacketizer", out _))
                throw new IOException("libdatachannel v0.25.0 with media support is required.");
            return (NativeLibrary.TryGetExport(library, "rtcChainRembHandler", out _),
                NativeLibrary.TryGetExport(library, "rtcGetTrackStatisticsV1", out _),
                NativeLibrary.TryGetExport(library, "rtcChainPliHandler", out _));
        }
        finally { NativeLibrary.Free(library); }
    }

    public int AddTrack(bool video, bool send, string streamId, string? profile = null,
        VideoStreamCodec videoCodec = VideoStreamCodec.H264AnnexB, RembCallback? onRemb = null, int audioChannels = 2,
        Action? onPli = null, bool duplexAudio = false, WhipSimulcast? simulcast = null)
    {
        string kind = video ? "video" : "audio";
        if (video && profile is not null)
            videoProfile = profile;
        byte payload = video ? (byte)96 : (byte)111;
        uint ssrc = (uint)RandomNumberGenerator.GetInt32(1, int.MaxValue);
        string direction = duplexAudio ? "sendrecv" : send ? "sendonly" : "recvonly";
        string vpFeedback = send ? "" : "a=rtcp-fb:96 nack pli\r\n";
        string vpLimits = send ? "" : ";max-fs=8160;max-fr=30";
        string nack = simulcast is null ? "a=rtcp-fb:96 nack\r\n" : "";
        string codec = !video ? $"a=rtpmap:111 opus/48000/2\r\na=fmtp:111 stereo=1;sprop-stereo={(send && audioChannels == 1 ? 0 : 1)}\r\n" : videoCodec switch
        {
            VideoStreamCodec.Vp8 => $"a=rtpmap:96 VP8/90000\r\n{(send ? "" : "a=fmtp:96 max-fs=8160;max-fr=30\r\n")}a=rtcp-fb:96 nack\r\n{vpFeedback}",
            VideoStreamCodec.Vp9 => $"a=rtpmap:96 VP9/90000\r\na=fmtp:96 profile-id=0{vpLimits}\r\na=rtcp-fb:96 nack\r\n{vpFeedback}",
            _ => $"a=rtpmap:96 H264/90000\r\na=fmtp:96 packetization-mode=1;profile-level-id={videoProfile};level-asymmetry-allowed=1\r\n{nack}"
        };
        bool enablePli = video && send && (supportsPli || simulcast is not null) && onPli is not null;
        if (enablePli)
            codec += "a=rtcp-fb:96 nack pli\r\n";
        bool enableRemb = simulcast is null && video && send && supportsRemb && onRemb is not null;
        if (enableRemb)
            codec += "a=rtcp-fb:96 goog-remb\r\n";
        string source = "";
        if (send)
        {
            source = $"a=msid:{streamId} {kind}\r\n";
            source += simulcast?.Sources ?? $"a=ssrc:{ssrc} cname:{streamId}\r\na=ssrc:{ssrc} msid:{streamId} {kind}\r\n";
        }
        int track = Check(rtcAddTrack(peer, $"m={kind} 9 UDP/TLS/RTP/SAVPF {payload}\r\na=mid:{kind}\r\na={direction}\r\na=rtcp-mux\r\n{codec}{source}"), "add track");
        lock (trackGate)
        {
            tracks.Add(track);
            if (video)
                videoCounters = new(track, 90000);
            else
                audioCounters = new(track, 48000);
        }
        if (simulcast is not null)
        {
            this.simulcast = simulcast;
            if (enablePli)
            {
                KeyFrameRequests[track] = onPli!;
                Check(rtcSetMessageCallback(track, OnSimulcastFeedback), "enable simulcast keyframe requests");
            }
            return track;
        }
        if (send)
        {
            nint cname = Marshal.StringToCoTaskMemUTF8(streamId);
            try
            {
                var config = new Packetizer
                {
                    Ssrc = ssrc, Cname = cname, PayloadType = payload,
                    ClockRate = video ? 90000u : 48000u, NalSeparator = 3,
                    SequenceNumber = (ushort)RandomNumberGenerator.GetInt32(65536)
                };
                Check(!video ? rtcSetOpusPacketizer(track, config) : videoCodec switch
                {
                    VideoStreamCodec.Vp8 => rtcSetVP8Packetizer(track, config),
                    VideoStreamCodec.Vp9 => rtcSetVP9Packetizer(track, config),
                    _ => rtcSetH264Packetizer(track, config)
                }, "set RTP packetizer");
            }
            finally { Marshal.FreeCoTaskMem(cname); }
            Check(rtcChainRtcpSrReporter(track), "enable RTCP sender reports");
            if (enablePli)
            {
                KeyFrameRequests[track] = onPli!;
                Check(rtcChainPliHandler(track, OnNativePli), "enable keyframe requests");
            }
            if (enableRemb)
                Check(rtcChainRembHandler(track, onRemb!), "enable REMB feedback");
            if (video)
                Check(rtcChainRtcpNackResponder(track, 512), "enable RTP retransmission");
        }
        else
        {
            Check(!video ? rtcSetOpusDepacketizer(track) : videoCodec switch
            {
                VideoStreamCodec.Vp8 => rtcSetVP8Depacketizer(track),
                VideoStreamCodec.Vp9 => rtcSetVP9Depacketizer(track),
                _ => rtcSetH264Depacketizer(track, 1)
            }, "set RTP depacketizer");
            Check(rtcChainRtcpReceivingSession(track), "enable RTCP receiver reports");
        }
        // The sendrecv track keeps the native packetizer. The receiving session
        // emits RTCP reports and passes incoming RTP through to the duplex reader.
        if (duplexAudio)
        {
            Check(rtcChainRtcpReceivingSession(track), "enable duplex RTCP receiver reports");
            Volatile.Write(ref duplex, true);
        }
        return track;
    }

    public async Task ConnectAsync(WebRtcEndpoint endpoint, bool sending, CancellationToken cancellation,
        Action<string>? validateVpAnswer = null, Func<string, IReadOnlyList<int>>? selectWhipTracks = null)
    {
        Check(rtcSetLocalDescription(peer, "offer"), "create SDP offer");
        await WaitAsync(gathered.Task, cancellation).ConfigureAwait(false);
        int size = Check(rtcGetLocalDescription(peer, null, 0), "size SDP offer");
        var buffer = new byte[size];
        Check(rtcGetLocalDescription(peer, buffer, size), "read SDP offer");
        string offer = Encoding.UTF8.GetString(buffer.AsSpan(0, size - 1));
        if (sending)
            offer = WebRtcSdp.PrepareWhipOffer(offer, simulcast);
        string answer = await endpoint.OfferAsync(offer, cancellation).ConfigureAwait(false);
        IReadOnlyList<int> openingTracks = tracks;
        if (selectWhipTracks is not null)
            openingTracks = selectWhipTracks(answer);
        else if (validateVpAnswer is null)
            WebRtcSdp.ValidateAnswer(answer, sending, videoProfile);
        else
            validateVpAnswer(answer);
        Check(rtcSetRemoteDescription(peer, answer, "answer"), "apply SDP answer");
        await WaitAsync(connected.Task, cancellation).ConfigureAwait(false);

        // libdatachannel can notify Connected before attaching DTLS transport to the tracks.
        var opening = Stopwatch.StartNew();
        while (openingTracks.Any(track => !rtcIsOpen(track)))
        {
            if (opening.Elapsed >= TimeSpan.FromSeconds(2))
                throw new IOException("The WebRTC audio and video tracks did not open.");
            await WaitAsync(Task.Delay(10, cancellation), cancellation).ConfigureAwait(false);
        }
    }

    public int CreateDataChannel(string label) => Check(rtcCreateDataChannel(peer, label), "create data channel");

    public async Task ConnectDuplexAsync(Func<string, CancellationToken, Task<string>> exchange,
        int audio, int dataChannel, CancellationToken cancellation)
    {
        Check(rtcSetLocalDescription(peer, "offer"), "create duplex SDP offer");
        await WaitAsync(gathered.Task, cancellation).ConfigureAwait(false);
        int size = Check(rtcGetLocalDescription(peer, null, 0), "size duplex SDP offer");
        var buffer = new byte[size];
        Check(rtcGetLocalDescription(peer, buffer, size), "read duplex SDP offer");
        Task<string> exchangeTask = exchange(Encoding.UTF8.GetString(buffer.AsSpan(0, size - 1)), cancellation);
        await WaitAsync(exchangeTask, cancellation).ConfigureAwait(false);
        string answer = await exchangeTask.ConfigureAwait(false);
        WebRtcSdp.ValidateDuplexAnswer(answer);
        Check(rtcSetRemoteDescription(peer, answer, "answer"), "apply duplex SDP answer");
        await WaitAsync(connected.Task, cancellation).ConfigureAwait(false);
        while (!rtcIsOpen(audio) || !rtcIsOpen(dataChannel))
            await WaitAsync(Task.Delay(10, cancellation), cancellation).ConfigureAwait(false);
    }

    private async Task WaitAsync(Task pending, CancellationToken cancellation)
    {
        Task result = await Task.WhenAny(pending, Completion).WaitAsync(cancellation).ConfigureAwait(false);
        await result.ConfigureAwait(false);
    }

    private static readonly ChannelMessageCallback OnSimulcastFeedback = ReadFeedback;

    private static unsafe void ReadFeedback(int track, nint data, int size, nint context)
    {
        if (size <= 0 || !KeyFrameRequests.TryGetValue(track, out var request)) return;
        var compound = new ReadOnlySpan<byte>((void*)data, size);
        while (compound.Length >= 4)
        {
            int length = (System.Buffers.Binary.BinaryPrimitives.ReadUInt16BigEndian(compound[2..]) + 1) * 4;
            if (length > compound.Length) return;
            if (length == 12 && compound[0] == 0x81 && compound[1] == 206)
            {
                request();
                return;
            }
            compound = compound[length..];
        }
    }

    public static unsafe void SendPacket(int track, ReadOnlySpan<byte> packet)
    {
        fixed (byte* data = packet)
            Check(rtcSendMessage(track, data, packet.Length), "send simulcast RTP/RTCP");
    }

    public static unsafe bool Send(int track, ReadOnlySpan<byte> sample, uint timestamp)
    {
        if (sample.IsEmpty || !rtcIsOpen(track))
            return false;
        Check(rtcSetTrackRtpTimestamp(track, timestamp), "set RTP timestamp");
        fixed (byte* data = sample)
            Check(rtcSendMessage(track, data, sample.Length), "send media");
        return true;
    }

    public void Dispose()
    {
        lock (trackGate)
        {
            if (disposed)
                return;
            Volatile.Write(ref disposed, true);
        }
        foreach (int track in tracks)
        {
            KeyFrameRequests.TryRemove(track, out _);
            rtcDeleteTrack(track);
        }
        rtcDeletePeerConnection(peer);
        completion.TrySetResult();
        GC.KeepAlive(onGathering);
        GC.KeepAlive(onState);
    }
    public ConnectionStatistics AddRtpStatistics(ConnectionStatistics statistics, bool resetInterval,
        WhipMediaTracks media = WhipMediaTracks.AudioVideo)
    {
        lock (trackGate)
        {
            if (disposed || !supportsRtpStatistics)
                return statistics;
            return statistics with
            {
                AudioRtp = media.HasFlag(WhipMediaTracks.Audio) ? audioCounters?.Read(resetInterval) : null,
                VideoRtp = media.HasFlag(WhipMediaTracks.Video) ? videoCounters?.Read(resetInterval) : null
            };
        }
    }

    private sealed class RtpCounters(int track, int clockRate)
    {
        private long sentBaseline, receivedBaseline;

        public RtpTrackStatistics? Read(bool resetInterval)
        {
            if (rtcGetTrackStatisticsV1(track, out var raw, 7) < 0)
                return null;

            RtcpReceptionReport? report = raw.LossFraction256 < 0 ? null : new(
                raw.LossFraction256 / 256d, (int)raw.CumulativeLost,
                TimeSpan.FromSeconds((double)raw.JitterTicks / clockRate),
                raw.RttMicroseconds < 0 ? null : TimeSpan.FromMicroseconds(raw.RttMicroseconds),
                TimeSpan.FromMicroseconds(raw.AgeMicroseconds));
            var result = new RtpTrackStatistics(raw.Sent, raw.Received, raw.Sent - sentBaseline,
                raw.Received - receivedBaseline, report);
            if (resetInterval)
            {
                sentBaseline = raw.Sent;
                receivedBaseline = raw.Received;
            }
            return result;
        }
    }
}
