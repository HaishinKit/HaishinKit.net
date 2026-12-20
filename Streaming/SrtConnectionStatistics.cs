
namespace HaishinKit.Streaming.Srt;

/// <summary>Data packets and bytes as counted by libsrt, including protocol headers and retransmissions.
/// Loss counts detected gaps. Drops count packets abandoned as too late.
/// Retransmissions are outbound. Undecryptable packets are inbound.</summary>
public readonly record struct SrtTraffic(long PacketsSent, long PacketsReceived, ulong BytesSent,
    ulong BytesReceived, int SendLoss, int ReceiveLoss, int Retransmitted, int SendDrops, int ReceiveDrops,
    int Undecryptable)
{
    public long UniquePacketsSent { get; init; }
    public long UniquePacketsReceived { get; init; }
    public ulong UniqueBytesSent { get; init; }
    public ulong UniqueBytesReceived { get; init; }
    public ulong ReceiveLossBytes { get; init; }
    public ulong RetransmittedBytes { get; init; }
    public ulong SendDropBytes { get; init; }
    public ulong ReceiveDropBytes { get; init; }
    public ulong UndecryptableBytes { get; init; }
    public int AcksSent { get; init; }
    public int AcksReceived { get; init; }
    public int NaksSent { get; init; }
    public int NaksReceived { get; init; }
    public TimeSpan SendingDuration { get; init; }
    public int FilterPacketsSent { get; init; }
    public int FilterPacketsReceived { get; init; }
    public int FilterPacketsRecovered { get; init; }
    public int FilterPacketsUnrecoverable { get; init; }
}

/// <summary>Queue sample. The send queue covers unacknowledged data and the receive queue covers
/// data awaiting delivery. AvailableBytes reports remaining capacity.</summary>
public readonly record struct SrtBufferStatistics(int Packets, int Bytes, TimeSpan Duration, int AvailableBytes);

/// <summary>A native SRT sample for one socket. Rates are decimal megabits per second.
/// RTT and bandwidth are libsrt estimates, which can contain initial values before traffic flows.
/// The stream ID is supplied by the Caller, including on the Listener's accepted socket.</summary>
public sealed record SrtConnectionStatistics(string? StreamId, TimeSpan ConnectionAge, TimeSpan IntervalDuration,
    SrtTraffic Total, SrtTraffic Interval, double SendMegabitsPerSecond, double ReceiveMegabitsPerSecond,
    double EstimatedBandwidthMegabitsPerSecond, TimeSpan RoundTripTime,
    TimeSpan SendDeliveryDelay, TimeSpan ReceiveDeliveryDelay)
{
    public SrtBufferStatistics? SendBuffer { get; init; }
    public SrtBufferStatistics? ReceiveBuffer { get; init; }
    public int IntervalRetransmissionsReceived { get; init; }
    public long IntervalBelatedPackets { get; init; }
    public TimeSpan AverageBelatedTime { get; init; }
    public int ReorderDistance { get; init; }
    public int ReorderTolerance { get; init; }
    public TimeSpan SendPacketPeriod { get; init; }
    public int FlowWindowPackets { get; init; }
    public int CongestionWindowPackets { get; init; }
    public int InFlightPackets { get; init; }
    public int MaximumTransmissionUnitBytes { get; init; }
    public double MaxSendMegabitsPerSecond { get; init; }
}
