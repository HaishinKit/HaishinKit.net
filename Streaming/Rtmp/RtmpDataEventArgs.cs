using System.Diagnostics;

namespace HaishinKit.Streaming.Rtmp;

/// <summary>Describes an incoming AMF data message or a server command.</summary>
public sealed class RtmpDataEventArgs : EventArgs
{
    internal RtmpDataEventArgs(string name, IReadOnlyList<object?> arguments, TimeSpan? timestamp)
    {
        Name = name;
        Arguments = arguments;
        Timestamp = timestamp;
    }

    /// <summary>The callback name, for example onMetaData. The optional @setDataFrame prefix is removed.</summary>
    public string Name { get; }

    /// <summary>Decoded AMF arguments, excluding the name, transaction ID and command object.</summary>
    /// <remarks>Numbers are doubles. Treat dictionaries and lists as read-only across subscribers.</remarks>
    public IReadOnlyList<object?> Arguments { get; }

    /// <summary>The unsigned RTMP timestamp in milliseconds converted to a duration, or null for commands.</summary>
    public TimeSpan? Timestamp { get; }

    internal static void Raise(object sender, EventHandler<RtmpDataEventArgs>? handlers,
        string name, IReadOnlyList<object?> arguments, TimeSpan? timestamp = null)
    {
        if (handlers is null) return;
        var data = new RtmpDataEventArgs(name, arguments, timestamp);
        foreach (var handler in Delegate.EnumerateInvocationList(handlers))
        {
            try { handler(sender, data); }
            catch (Exception error) { Trace.TraceWarning("RTMP callback failed ({0}).", error.GetType().Name); }
        }
    }
}
