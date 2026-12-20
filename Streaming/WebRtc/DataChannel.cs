using System.Runtime.InteropServices;

namespace HaishinKit.Streaming.WebRtc;

internal static unsafe class DataChannel
{
    private const string Library = "datachannel";

    [StructLayout(LayoutKind.Sequential)]
    internal struct TrackStatistics
    {
        public long Sent, Received, LossFraction256, CumulativeLost, JitterTicks, RttMicroseconds, AgeMicroseconds;
    }

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcGetTrackStatisticsV1(int track, out TrackStatistics values, int count);

    [StructLayout(LayoutKind.Sequential)]
    internal struct Configuration
    {
        public nint IceServers;
        public int IceServersCount;
        public nint ProxyServer, BindAddress;
        public int CertificateType;
        public nint CertificatePemFile, KeyPemFile, KeyPemPass;
        public int TransportPolicy;
        public byte EnableIceTcp, EnableIceUdpMux, DisableAutoNegotiation, ForceMediaTransport;
        public ushort PortRangeBegin, PortRangeEnd;
        public int Mtu, MaxMessageSize;
        public byte DisableFingerprintVerification;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Packetizer
    {
        public uint Ssrc;
        public nint Cname;
        public byte PayloadType;
        public uint ClockRate;
        public ushort SequenceNumber;
        public uint Timestamp;
        public ushort MaxFragmentSize;
        public int NalSeparator, ObuPacketization;
        public byte PlayoutDelayId;
        public ushort PlayoutDelayMin, PlayoutDelayMax;
        public byte ColorSpaceId, ChromaHorizontal, ChromaVertical, Range, Primaries, Transfer, Matrix;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct FrameInfo
    {
        public uint Timestamp;
        public byte PayloadType;
        public double TimestampSeconds;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void StateCallback(int peer, int state, nint context);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void FrameCallback(int track, nint data, int size, in FrameInfo info, nint context);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void RembCallback(int track, uint bitrate, nint context);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcChainRembHandler(int track, RembCallback callback);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void PliCallback(int track, nint context);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcChainPliHandler(int track, PliCallback callback);


    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void ChannelMessageCallback(int id, nint data, int size, nint context);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void ChannelClosedCallback(int id, nint context);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcCreateDataChannel(int peer, [MarshalAs(UnmanagedType.LPUTF8Str)] string label);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcDeleteDataChannel(int channel);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcSetMessageCallback(int channel, ChannelMessageCallback callback);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcSetClosedCallback(int channel, ChannelClosedCallback callback);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcMaxMessageSize(int channel);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcGetBufferedAmount(int channel);

    internal static int Check(int result, string operation)
    {
        if (result < 0)
            throw new IOException($"libdatachannel {operation} failed ({result}).");
        return result;
    }

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcCreatePeerConnection(in Configuration config);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcDeletePeerConnection(int peer);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcDeleteTrack(int track);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcSetStateChangeCallback(int peer, StateCallback callback);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcSetGatheringStateChangeCallback(int peer, StateCallback callback);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcSetLocalDescription(int peer, [MarshalAs(UnmanagedType.LPUTF8Str)] string type);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcGetLocalDescription(int peer, byte[]? buffer, int size);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcSetRemoteDescription(int peer, [MarshalAs(UnmanagedType.LPUTF8Str)] string sdp, [MarshalAs(UnmanagedType.LPUTF8Str)] string type);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcAddTrack(int peer, [MarshalAs(UnmanagedType.LPUTF8Str)] string description);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcSetH264Packetizer(int track, in Packetizer config);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcSetVP8Packetizer(int track, in Packetizer config);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcSetVP9Packetizer(int track, in Packetizer config);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcSetVP8Depacketizer(int track);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcSetVP9Depacketizer(int track);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcRequestKeyframe(int track);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcSetOpusPacketizer(int track, in Packetizer config);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcSetH264Depacketizer(int track, int separator);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcSetOpusDepacketizer(int track);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcChainRtcpReceivingSession(int track);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcChainRtcpSrReporter(int track);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcChainRtcpNackResponder(int track, uint packetCount);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcSetFrameCallback(int track, FrameCallback callback);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcSetTrackRtpTimestamp(int track, uint timestamp);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcSendMessage(int track, byte* data, int size);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    internal static extern bool rtcIsOpen(int track);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rtcGetTrackRtcpSyncTimestamps(int track, out ulong rtp, out ulong ntp);
}
