using System.Diagnostics;

namespace HaishinKit.Streaming.Rtmp;

/// <summary>Exact timestamp of a received Enhanced RTMP tag with a nanosecond modifier.</summary>
public sealed class RtmpTimestampEventArgs : EventArgs
{
    internal RtmpTimestampEventArgs(bool video, uint milliseconds, int nanos) =>
        (IsVideo, TimestampMilliseconds, NanosecondOffset) = (video, milliseconds, nanos);

    /// <summary>True for video, false for audio.</summary>
    public bool IsVideo { get; }

    /// <summary>Unsigned RTMP timestamp, in milliseconds, before composition time or wrap adjustment.</summary>
    public uint TimestampMilliseconds { get; }

    /// <summary>Sub-millisecond portion, in nanoseconds from 0 through 999,999.</summary>
    public int NanosecondOffset { get; }

    /// <summary>Combined wire time in nanoseconds. Wraps with the 32-bit RTMP millisecond clock.</summary>
    public long TimestampNanoseconds => TimestampMilliseconds * 1_000_000L + NanosecondOffset;
}

/// <summary>Replacement color information received in video decode order.</summary>
public sealed class RtmpColorInfoEventArgs : EventArgs
{
    internal RtmpColorInfoEventArgs(RtmpColorInfo? info, uint milliseconds, int nanos) =>
        (ColorInfo, TimestampNanoseconds) = (info, milliseconds * 1_000_000L + nanos);

    /// <summary>Source metadata for subsequent video, or null when the peer resets it.</summary>
    public RtmpColorInfo? ColorInfo { get; }

    /// <summary>Wire timestamp of the metadata tag in nanoseconds, including any ModEx offset.</summary>
    public long TimestampNanoseconds { get; }
}

internal sealed class RtmpMediaEvents
{
    internal volatile RtmpColorInfo? ColorInfo;
    internal event EventHandler<RtmpColorInfoEventArgs>? ColorInfoChanged;
    internal event EventHandler<RtmpTimestampEventArgs>? TimestampReceived;

    internal void OnColor(object sender, RtmpColorInfo? info, uint stamp, int nanos)
    {
        ColorInfo = info;
        if (ColorInfoChanged is { } handlers)
            Raise(sender, handlers, new RtmpColorInfoEventArgs(info, stamp, nanos));
    }

    internal void OnTimestamp(object sender, bool video, uint stamp, int nanos)
    {
        if (TimestampReceived is { } handlers)
            Raise(sender, handlers, new RtmpTimestampEventArgs(video, stamp, nanos));
    }

    private static void Raise<T>(object sender, EventHandler<T> handlers, T args) where T : EventArgs
    {
        foreach (var handler in Delegate.EnumerateInvocationList(handlers))
        {
            try { handler(sender, args); }
            catch (Exception error) { Trace.TraceWarning("RTMP media handler failed ({0}).", error.GetType().Name); }
        }
    }
}
