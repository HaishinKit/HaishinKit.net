using System.Runtime.InteropServices;
using HaishinKit.Mixer.Audio;

namespace HaishinKit.Mixer.Devices;

/// <summary>PipeWire nodes and blocking 48 kHz stereo PCM16 streams via libhkaudio.</summary>
/// <remarks>Run capture and playback on separate workers. Device IDs are PipeWire node names.</remarks>
public static class PipeWireAudio
{
    private delegate void Device([MarshalAs(UnmanagedType.LPUTF8Str)] string id,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string label, int playback);
    private delegate void Disconnect();
    private delegate int Cancelled();

    [DllImport("hkaudio")] private static extern int hk_audio_list(Device device);
    [DllImport("hkaudio")] private static extern nint hk_audio_open_cancellable(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? name, int playback, Disconnect disconnect, Cancelled cancelled);
    [DllImport("hkaudio")] private static extern void hk_audio_stop(nint stream);
    [DllImport("hkaudio")] private static extern void hk_audio_close(nint stream);
    [DllImport("hkaudio")] private static extern int hk_audio_transfer(nint stream, [In, Out] short[] pcm, int frames);
    [DllImport("hkaudio")] private static extern int hk_audio_write(nint stream, [In] short[] pcm, int frames, int timeoutMs);

    private static bool Missing(Exception e) =>
        e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException;

    /// <summary>Returns an empty list when the PipeWire service or native bridge is unavailable.</summary>
    public static IReadOnlyList<MediaDevice> ListDevices()
    {
        if (!OperatingSystem.IsLinux()) return [];
        try { return EnumerateDevices(); }
        catch (Exception e) when (Missing(e) || e is IOException) { return []; }
    }

    internal static IReadOnlyList<MediaDevice> EnumerateDevices()
    {
        var result = new List<MediaDevice>();
        int ok = hk_audio_list((id, label, playback) =>
        {
            if (!string.IsNullOrWhiteSpace(id))
                result.Add(new(id, label, playback != 0 ? MediaDeviceKind.Speaker : MediaDeviceKind.Microphone));
        });
        return ok != 0 ? result : throw new IOException("PipeWire device discovery failed.");
    }

    /// <summary>Delivers a new array of 960 stereo frames (20 ms) per callback until cancellation.</summary>
    /// <remarks>If <paramref name="receive"/> throws an <see cref="IOException"/> during a requested
    /// stop, the original exception reaches the caller.</remarks>
    public static void Read(string id, Action<short[]> receive, CancellationToken cancellation) =>
        Read(id, receive, cancellation, null, reuseBuffer: false);

    internal static void Read(string id, Action<short[]> receive, CancellationToken cancellation, TimeProvider? clock,
        bool reuseBuffer)
    {
        ArgumentNullException.ThrowIfNull(receive);
        StreamAudio(id, false, cancellation, (stream, notification) =>
        {
            MicrophoneTimeout.ReadBlocks(receive, cancellation, pcm => hk_audio_transfer(stream, pcm, pcm.Length / 2) != 0,
                () => hk_audio_stop(stream), clock, notification.Token, reuseBuffer);
        });
    }

    /// <summary>Plays interleaved stereo blocks until cancellation. The provider must honor its token
    /// so cancellation or a device disconnect can interrupt a pending request.</summary>
    /// <exception cref="IOException">The device disconnected or a timed write stalled for three
    /// seconds. Older native bridges without hk_audio_write only support untimed transfers.</exception>
    public static void Play(string id, Func<CancellationToken, short[]> next, CancellationToken cancellation)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        PlayCore(id, next, cancellation);
    }

    internal static void PlayDefault(Func<CancellationToken, short[]> next, CancellationToken cancellation) =>
        PlayCore(null, next, cancellation);

    private static void PlayCore(string? id, Func<CancellationToken, short[]> next, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(next);
        StreamAudio(id, true, cancellation, (stream, notification) =>
        {
            // PipeWire splits the complete block inside the bridge.
            int Write(short[] pcm, int _, int frames, int timeoutMs) =>
                timeoutMs == 0 ? hk_audio_transfer(stream, pcm, frames) : hk_audio_write(stream, pcm, frames, timeoutMs);
            notification.RunBlocking(next, "PipeWire", Write);
        });
    }

    private static void StreamAudio(string? id, bool playback, CancellationToken cancellation,
        Action<nint, SpeakerSource.DeviceDisconnect> transfer)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!playback || id != null) ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (id != null && id.Contains('\0')) throw new ArgumentException("Invalid node name.", nameof(id));
        using var link = SpeakerSource.LinkDevice(cancellation, playback, out var stopped);
        var notification = new SpeakerSource.DeviceDisconnect(cancellation, playback, stopped);
        Disconnect disconnect = notification.Notify;
        nint stream;
        try { stream = OperatingSystem.IsLinux() ? hk_audio_open_cancellable(id, playback ? 1 : 0, disconnect,
            () => cancellation.IsCancellationRequested ? 1 : 0) : 0; }
        catch (Exception e) when (Missing(e)) { throw new IOException("PipeWire bridge is unavailable.", e); }
        if (stream == 0)
        {
            cancellation.ThrowIfCancellationRequested();
            throw new IOException($"Cannot connect to PipeWire node '{id}'.");
        }
        try
        {
            using var registration = cancellation.Register(() => hk_audio_stop(stream));
            transfer(stream, notification);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested || stopped.IsCancellationRequested) { }
        // Preserve receiver failures on an explicit stop.
        catch (IOException) when (!playback && stopped.IsCancellationRequested && !cancellation.IsCancellationRequested) { }
        finally
        {
            hk_audio_close(stream);
            GC.KeepAlive(disconnect);
            notification.WaitAfterClose();
        }
        notification.ThrowDisconnected($"PipeWire node '{id}' disconnected.");
    }
}
