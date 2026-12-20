using System.Runtime.InteropServices;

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

    private static bool Missing(Exception e) =>
        e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException;

    /// <summary>Returns an empty list when the PipeWire service or native bridge is unavailable.</summary>
    public static IReadOnlyList<MediaDevice> ListDevices()
    {
        if (!OperatingSystem.IsLinux()) return [];
        var result = new List<MediaDevice>();
        try
        {
            int ok = hk_audio_list((id, label, playback) =>
            {
                if (!string.IsNullOrWhiteSpace(id))
                    result.Add(new(id, label, playback != 0 ? MediaDeviceKind.Speaker : MediaDeviceKind.Microphone));
            });
            return ok != 0 ? result : [];
        }
        catch (Exception e) when (Missing(e)) { return []; }
    }

    /// <summary>Delivers a new array of 960 stereo frames (20 ms) per callback until cancellation.</summary>
    public static void Read(string id, Action<short[]> receive, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(receive);
        StreamAudio(id, false, cancellation, (stream, token) =>
        {
            while (!token.IsCancellationRequested)
            {
                var pcm = new short[960 * 2];
                if (hk_audio_transfer(stream, pcm, 960) == 0) return;
                if (!token.IsCancellationRequested) receive(pcm);
            }
        });
    }

    /// <summary>Plays interleaved stereo blocks until cancellation. The provider must honor its token
    /// so cancellation or a device disconnect can interrupt a pending request.</summary>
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
        StreamAudio(id, true, cancellation, (stream, token) =>
        {
            while (!token.IsCancellationRequested)
            {
                var pcm = next(token);
                if (token.IsCancellationRequested) return;
                if (pcm.Length == 0 || (pcm.Length & 1) != 0)
                    throw new ArgumentException("Expected a non-empty block of stereo PCM16.", nameof(next));
                if (hk_audio_transfer(stream, pcm, pcm.Length / 2) == 0) return;
            }
        });
    }

    private static void StreamAudio(string? id, bool playback, CancellationToken cancellation,
        Action<nint, CancellationToken> transfer)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!playback || id != null) ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (id != null && id.Contains('\0')) throw new ArgumentException("Invalid node name.", nameof(id));
        using var stopped = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        // Never run provider callbacks inline under PipeWire's thread-loop lock.
        Task notification = Task.CompletedTask;
        Disconnect disconnect = () => notification = stopped.CancelAsync();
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
            transfer(stream, stopped.Token);
        }
        catch (Exception e) when ((e is OperationCanceledException or IOException) &&
                                  (cancellation.IsCancellationRequested || stopped.IsCancellationRequested)) { }
        finally
        {
            hk_audio_close(stream);
            GC.KeepAlive(disconnect);
            notification.GetAwaiter().GetResult();
        }
        cancellation.ThrowIfCancellationRequested();
        throw new IOException($"PipeWire node '{id}' disconnected.");
    }
}
