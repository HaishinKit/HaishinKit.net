using System.Collections.ObjectModel;
using System.Diagnostics;

namespace HaishinKit.Streaming.Rtmp;

internal enum RtmpStreamAction { None, Start, Fail, Stop }

/// <summary>Describes a local or server-reported RTMP connection or stream status.</summary>
public sealed class RtmpStatusEventArgs : EventArgs
{
    /// <summary>Creates an RTMP status notification.</summary>
    /// <param name="code">The status identifier, such as NetStream.Play.Start.</param>
    /// <param name="level">The severity, typically status, warning or error.</param>
    /// <param name="description">An optional human-readable explanation.</param>
    public RtmpStatusEventArgs(string code, string level, string? description = null)
    {
        Code = code;
        Level = level;
        Description = description;
    }

    /// <summary>The RTMP status code.</summary>
    public string Code { get; }

    /// <summary>The RTMP severity level.</summary>
    public string Level { get; }

    /// <summary>The peer's explanation when supplied. It may contain stream names or other private data.</summary>
    public string? Description { get; }

    /// <summary>The peer's AMF status object, or an empty dictionary for a locally generated notification.</summary>
    /// <remarks>Treat nested objects and lists as read-only. Other subscribers see the same values.</remarks>
    public IReadOnlyDictionary<string, object?> Info { get; private init; } =
        ReadOnlyDictionary<string, object?>.Empty;

    internal bool IsConnectionError => Level == "error" ||
        Code is "NetConnection.Connect.Rejected" or "NetConnection.Connect.Failed" or "NetConnection.Connect.InvalidApp";

    internal static RtmpStatusEventArgs? FromCommand(List<object?> command, string? fallbackCode = null)
    {
        var info = command.OfType<Dictionary<string, object?>>().LastOrDefault();
        string? code = info?.GetValueOrDefault("code") as string;
        if (string.IsNullOrWhiteSpace(code)) code = fallbackCode;
        if (code is null)
            return null;
        string level = info?.GetValueOrDefault("level") as string ?? (command[0] is "_error" ? "error" : "status");
        return new(code, level, info?.GetValueOrDefault("description") as string)
        {
            Info = info?.AsReadOnly() ?? ReadOnlyDictionary<string, object?>.Empty
        };
    }

    internal static RtmpStreamAction ClassifyStreamCommand(List<object?> command, bool playing,
        out RtmpStatusEventArgs? status)
    {
        string? method = command.FirstOrDefault() as string;
        status = method is "onStatus" or "_error"
            ? FromCommand(command, method == "_error" || RtmpPublisher.StatusField(command, "level") == "error"
                ? "NetStream.Failed" : null)
            : null;
        string? code = status?.Code;

        // Preserve publish acknowledgement precedence. An explicit playback error
        // must never signal readiness or drain the decoder as a normal stop.
        if (!playing && code == "NetStream.Publish.Start")
            return RtmpStreamAction.Start;
        if (method == "_error" || status?.Level == "error" ||
            code is "NetStream.Play.StreamNotFound" or "NetStream.Play.Failed" or "NetStream.Publish.BadName")
            return RtmpStreamAction.Fail;
        if (playing && code == "NetStream.Play.Start")
            return RtmpStreamAction.Start;
        if (method is "close" or "closeStream" or "deleteStream" ||
            code is "NetStream.Play.Stop" or "NetStream.Play.Complete" or "NetStream.Unpublish.Success")
            return RtmpStreamAction.Stop;
        return RtmpStreamAction.None;
    }

    internal static void Raise(object sender, EventHandler<RtmpStatusEventArgs>? handlers, RtmpStatusEventArgs status)
    {
        foreach (var handler in Delegate.EnumerateInvocationList(handlers))
        {
            try { handler(sender, status); }
            catch (Exception error) { Trace.TraceWarning("RTMP status handler failed ({0}).", error.GetType().Name); }
        }
    }
}
