using System.Runtime.InteropServices;

namespace HaishinKit.Streaming.Srt;

public sealed unsafe partial class SrtSocket
{
    private readonly object statisticsGate = new();
    private long statisticsBaseline;
    // srt_bstats writes the entire caller-owned CBytePerfMon with no size parameter.
    // The 1.5.7 desktop header has the same 82 fields and 496-byte layout as 1.5.6.
    private static readonly Lazy<bool> SupportedStatisticsAbi = new(() =>
        Native.srt_getversion() is 0x010506 or 0x010507 && sizeof(NativeStatistics) == 496);

    /// <summary>Reads libsrt 1.5.6 or 1.5.7 counters. Null denotes an unavailable native sample.
    /// With resetInterval, the returned interval ends at this sample and the next interval starts here.</summary>
    public SrtConnectionStatistics? GetStatistics(bool resetInterval = false)
    {
        if (listener || handle.IsClosed)
            return null;

        lock (statisticsGate)
        {
            try
            {
                if (!SupportedStatisticsAbi.Value ||
                    Native.srt_bstats(handle, out var stats, resetInterval ? 1 : 0) < 0)
                    return null;

                long duration = Math.Max(0, stats.msTimeStamp - statisticsBaseline);
                if (resetInterval)
                    statisticsBaseline = stats.msTimeStamp;
                return new SrtConnectionStatistics(StreamId, TimeSpan.FromMilliseconds(stats.msTimeStamp), TimeSpan.FromMilliseconds(duration),
                    new(stats.pktSentTotal, stats.pktRecvTotal, stats.byteSentTotal, stats.byteRecvTotal,
                        stats.pktSndLossTotal, stats.pktRcvLossTotal, stats.pktRetransTotal, stats.pktSndDropTotal,
                        stats.pktRcvDropTotal, stats.pktRcvUndecryptTotal)
                    {
                        UniquePacketsSent = stats.pktSentUniqueTotal,
                        UniquePacketsReceived = stats.pktRecvUniqueTotal,
                        UniqueBytesSent = stats.byteSentUniqueTotal,
                        UniqueBytesReceived = stats.byteRecvUniqueTotal,
                        ReceiveLossBytes = stats.byteRcvLossTotal,
                        RetransmittedBytes = stats.byteRetransTotal,
                        SendDropBytes = stats.byteSndDropTotal,
                        ReceiveDropBytes = stats.byteRcvDropTotal,
                        UndecryptableBytes = stats.byteRcvUndecryptTotal,
                        AcksSent = stats.pktSentACKTotal,
                        AcksReceived = stats.pktRecvACKTotal,
                        NaksSent = stats.pktSentNAKTotal,
                        NaksReceived = stats.pktRecvNAKTotal,
                        FilterPacketsSent = stats.pktSndFilterExtraTotal,
                        FilterPacketsReceived = stats.pktRcvFilterExtraTotal,
                        FilterPacketsRecovered = stats.pktRcvFilterSupplyTotal,
                        FilterPacketsUnrecoverable = stats.pktRcvFilterLossTotal,
                        SendingDuration = TimeSpan.FromMicroseconds(stats.usSndDurationTotal)
                    },
                    new(stats.pktSent, stats.pktRecv, stats.byteSent, stats.byteRecv,
                        stats.pktSndLoss, stats.pktRcvLoss, stats.pktRetrans, stats.pktSndDrop,
                        stats.pktRcvDrop, stats.pktRcvUndecrypt)
                    {
                        UniquePacketsSent = stats.pktSentUnique,
                        UniquePacketsReceived = stats.pktRecvUnique,
                        UniqueBytesSent = stats.byteSentUnique,
                        UniqueBytesReceived = stats.byteRecvUnique,
                        ReceiveLossBytes = stats.byteRcvLoss,
                        RetransmittedBytes = stats.byteRetrans,
                        SendDropBytes = stats.byteSndDrop,
                        ReceiveDropBytes = stats.byteRcvDrop,
                        UndecryptableBytes = stats.byteRcvUndecrypt,
                        AcksSent = stats.pktSentACK,
                        AcksReceived = stats.pktRecvACK,
                        NaksSent = stats.pktSentNAK,
                        NaksReceived = stats.pktRecvNAK,
                        FilterPacketsSent = stats.pktSndFilterExtra,
                        FilterPacketsReceived = stats.pktRcvFilterExtra,
                        FilterPacketsRecovered = stats.pktRcvFilterSupply,
                        FilterPacketsUnrecoverable = stats.pktRcvFilterLoss,
                        SendingDuration = TimeSpan.FromMicroseconds(stats.usSndDuration)
                    },
                    stats.mbpsSendRate, stats.mbpsRecvRate, stats.mbpsBandwidth, TimeSpan.FromMilliseconds(stats.msRTT),
                    TimeSpan.FromMilliseconds(stats.msSndTsbPdDelay), TimeSpan.FromMilliseconds(stats.msRcvTsbPdDelay))
                {
                    SendBuffer = stats.byteAvailSndBuf == 0 && stats.pktSndBuf == 0 ? null :
                        new(stats.pktSndBuf, stats.byteSndBuf, TimeSpan.FromMilliseconds(stats.msSndBuf), stats.byteAvailSndBuf),
                    ReceiveBuffer = stats.byteAvailRcvBuf == 0 && stats.pktRcvBuf == 0 ? null :
                        new(stats.pktRcvBuf, stats.byteRcvBuf, TimeSpan.FromMilliseconds(stats.msRcvBuf), stats.byteAvailRcvBuf),
                    IntervalRetransmissionsReceived = stats.pktRcvRetrans,
                    IntervalBelatedPackets = stats.pktRcvBelated,
                    AverageBelatedTime = TimeSpan.FromMilliseconds(stats.pktRcvAvgBelatedTime),
                    ReorderDistance = stats.pktReorderDistance,
                    ReorderTolerance = stats.pktReorderTolerance,
                    SendPacketPeriod = TimeSpan.FromMicroseconds(stats.usPktSndPeriod),
                    FlowWindowPackets = stats.pktFlowWindow,
                    CongestionWindowPackets = stats.pktCongestionWindow,
                    InFlightPackets = stats.pktFlightSize,
                    MaximumTransmissionUnitBytes = stats.byteMSS,
                    MaxSendMegabitsPerSecond = stats.mbpsMaxBW
                };
            }
            catch (ObjectDisposedException) { return null; }
            catch (EntryPointNotFoundException) { return null; }
        }
    }

    // CBytePerfMon in libsrt v1.5.6 and v1.5.7. Keep all trailing fields because libsrt writes the whole structure.
    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    private struct NativeStatistics
    {
        public long msTimeStamp;
        public long pktSentTotal;
        public long pktRecvTotal;
        public int pktSndLossTotal;
        public int pktRcvLossTotal;
        public int pktRetransTotal;
        public int pktSentACKTotal;
        public int pktRecvACKTotal;
        public int pktSentNAKTotal;
        public int pktRecvNAKTotal;
        public long usSndDurationTotal;
        public int pktSndDropTotal;
        public int pktRcvDropTotal;
        public int pktRcvUndecryptTotal;
        public ulong byteSentTotal;
        public ulong byteRecvTotal;
        public ulong byteRcvLossTotal;
        public ulong byteRetransTotal;
        public ulong byteSndDropTotal;
        public ulong byteRcvDropTotal;
        public ulong byteRcvUndecryptTotal;
        public long pktSent;
        public long pktRecv;
        public int pktSndLoss;
        public int pktRcvLoss;
        public int pktRetrans;
        public int pktRcvRetrans;
        public int pktSentACK;
        public int pktRecvACK;
        public int pktSentNAK;
        public int pktRecvNAK;
        public double mbpsSendRate;
        public double mbpsRecvRate;
        public long usSndDuration;
        public int pktReorderDistance;
        public double pktRcvAvgBelatedTime;
        public long pktRcvBelated;
        public int pktSndDrop;
        public int pktRcvDrop;
        public int pktRcvUndecrypt;
        public ulong byteSent;
        public ulong byteRecv;
        public ulong byteRcvLoss;
        public ulong byteRetrans;
        public ulong byteSndDrop;
        public ulong byteRcvDrop;
        public ulong byteRcvUndecrypt;
        public double usPktSndPeriod;
        public int pktFlowWindow;
        public int pktCongestionWindow;
        public int pktFlightSize;
        public double msRTT;
        public double mbpsBandwidth;
        public int byteAvailSndBuf;
        public int byteAvailRcvBuf;
        public double mbpsMaxBW;
        public int byteMSS;
        public int pktSndBuf;
        public int byteSndBuf;
        public int msSndBuf;
        public int msSndTsbPdDelay;
        public int pktRcvBuf;
        public int byteRcvBuf;
        public int msRcvBuf;
        public int msRcvTsbPdDelay;
        public int pktSndFilterExtraTotal;
        public int pktRcvFilterExtraTotal;
        public int pktRcvFilterSupplyTotal;
        public int pktRcvFilterLossTotal;
        public int pktSndFilterExtra;
        public int pktRcvFilterExtra;
        public int pktRcvFilterSupply;
        public int pktRcvFilterLoss;
        public int pktReorderTolerance;
        public long pktSentUniqueTotal;
        public long pktRecvUniqueTotal;
        public ulong byteSentUniqueTotal;
        public ulong byteRecvUniqueTotal;
        public long pktSentUnique;
        public long pktRecvUnique;
        public ulong byteSentUnique;
        public ulong byteRecvUnique;
    }

    private static partial class Native
    {
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern uint srt_getversion();
        [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
        internal static extern int srt_bstats(SocketHandle socket, out NativeStatistics stats, int clear);
    }
}
