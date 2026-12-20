using System.Text;

namespace HaishinKit.Streaming.Srt;

/// <summary>Caller settings in milliseconds. Explicit URL values take precedence.</summary>
public sealed record SrtCallerOptions(string? StreamId = null, int? LatencyMilliseconds = null,
    int? ConnectTimeoutMilliseconds = null)
{
    internal const int DefaultTimeout = 2000;

    internal bool IsValid =>
        LatencyMilliseconds is null or (>= 0 and <= ushort.MaxValue) && ConnectTimeoutMilliseconds is null or > 0 &&
        (StreamId is null || !StreamId.Contains('\0') && Encoding.UTF8.GetByteCount(StreamId) <= 512);
}

/// <summary>Listener receive latency in milliseconds. Null preserves the live-mode default.</summary>
public sealed record SrtListenerOptions(int? ReceiveLatencyMilliseconds = null)
{
    internal void Validate()
    {
        if (ReceiveLatencyMilliseconds is < 0 or > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(ReceiveLatencyMilliseconds));
    }
}
