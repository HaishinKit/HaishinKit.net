using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace HaishinKit.Mixer.Devices;

/// <summary>macOS CoreAudio endpoints and bounded 48 kHz stereo PCM16 device streams.</summary>
internal static class MacAudio
{
    internal const string DefaultOutput = "default:mac";
    private const string Library = "hkmacaudio";
    private const string InputPrefix = "mac-audio-in:";
    internal const string OutputPrefix = "mac-audio-out:";
    private delegate void Device([MarshalAs(UnmanagedType.LPUTF8Str)] string id,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int playback);
    private delegate void Disconnect();
    private delegate int Cancelled();

    internal static IReadOnlyList<MediaDevice> ListDevices()
    {
        if (!OperatingSystem.IsMacOS()) return [];
        var devices = new List<MediaDevice>();
        try
        {
            int result = ListNative((id, name, playback) =>
            {
                if (!string.IsNullOrWhiteSpace(id))
                    devices.Add(new(id, name, playback != 0 ? MediaDeviceKind.Speaker : MediaDeviceKind.Microphone));
            });
            if (result != 0) throw new IOException($"CoreAudio device discovery failed ({result}).");
            return devices;
        }
        catch (Exception error) when (Missing(error)) { return []; }
    }

    /// <summary>Permission status without requesting access: 0 undetermined, 1 restricted, 2 denied, 3 authorized.</summary>
    internal static int MicrophoneAuthorization => OperatingSystem.IsMacOS() ? AuthorizationNative() : -1;

    internal static unsafe void Read(string id, Action<short[]> receive, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(receive);
        StreamAudio(id, false, cancellation, (stream, token) =>
        {
            while (!token.IsCancellationRequested)
            {
                var pcm = new short[960 * 2];
                int result;
                fixed (short* samples = pcm) result = TransferNative(stream, samples, 960);
                if (result == 0) return;
                CheckTransfer(result);
                if (!token.IsCancellationRequested) receive(pcm);
            }
        });
    }

    /// <remarks>The provider runs on the owning worker and must honor its cancellation token.</remarks>
    internal static unsafe void Play(string id, Func<CancellationToken, short[]> next, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(next);
        if (id == DefaultOutput)
        {
            cancellation.ThrowIfCancellationRequested();
            // The native bridge enumerates the preferred CoreAudio output first.
            // Requery here so a settings snapshot does not pin a disconnected device.
            id = ListDevices().FirstOrDefault(d => d.Kind == MediaDeviceKind.Speaker)?.Id
                ?? throw new IOException("No macOS audio output is available.");
        }
        StreamAudio(id, true, cancellation, (stream, token) =>
        {
            while (!token.IsCancellationRequested)
            {
                var pcm = next(token);
                if (token.IsCancellationRequested) return;
                if (pcm is null || pcm.Length == 0 || (pcm.Length & 1) != 0)
                    throw new ArgumentException("Expected non-empty interleaved stereo PCM16.", nameof(next));
                fixed (short* samples = pcm)
                {
                    for (int offset = 0; offset < pcm.Length && !token.IsCancellationRequested;)
                    {
                        int frames = Math.Min(960, (pcm.Length - offset) / 2);
                        int result = TransferNative(stream, samples + offset, frames);
                        if (result == 0) return;
                        CheckTransfer(result);
                        offset += frames * 2;
                    }
                }
            }
        });
    }

    private static void StreamAudio(string id, bool playback, CancellationToken cancellation,
        Action<AudioHandle, CancellationToken> transfer)
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("macOS audio devices require macOS.");
        cancellation.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        string prefix = playback ? OutputPrefix : InputPrefix;
        if (!id.StartsWith(prefix, StringComparison.Ordinal) || id.Length == prefix.Length || id.Contains('\0'))
            throw new ArgumentException("Choose a macOS endpoint returned by MediaDevices.ListDevices().", nameof(id));
        using var stopped = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        Task notification = Task.CompletedTask;
        Disconnect disconnect = () => Interlocked.Exchange(ref notification, stopped.CancelAsync());
        Cancelled cancelled = () => cancellation.IsCancellationRequested ? 1 : 0;
        AudioHandle stream;
        try
        {
            nint native = OpenNative(id[prefix.Length..], playback ? 1 : 0, disconnect, cancelled, out int status);
            if (native == 0)
            {
                cancellation.ThrowIfCancellationRequested();
                throw OpenError(status);
            }
            stream = new(native);
        }
        catch (Exception error) when (Missing(error))
        {
            throw new IOException("Build and place libhkmacaudio.dylib beside the macOS application.", error);
        }
        try
        {
            using var registration = cancellation.Register(() => StopNative(stream));
            transfer(stream, stopped.Token);
        }
        catch (OperationCanceledException) when (stopped.IsCancellationRequested) { }
        finally
        {
            // Native close waits for in-flight disconnect callbacks before their delegates can be collected.
            stream.Dispose();
            GC.KeepAlive(disconnect);
            GC.KeepAlive(cancelled);
            notification.GetAwaiter().GetResult();
        }
        cancellation.ThrowIfCancellationRequested();
        throw new IOException("The selected macOS audio endpoint stopped or changed configuration.");
    }

    private static Exception OpenError(int status) => status switch
    {
        -2 => new IOException("The selected macOS audio endpoint is unavailable."),
        -3 => new IOException("Microphone access requires NSMicrophoneUsageDescription in the application bundle."),
        -4 => new UnauthorizedAccessException("Microphone access is denied. Allow this app in System Settings > Privacy & Security > Microphone."),
        _ => new IOException($"Cannot start the selected macOS audio endpoint ({status}).")
    };
    private static void CheckTransfer(int result)
    {
        if (result != 1) throw new IOException($"macOS audio transfer failed ({result}).");
    }
    private static bool Missing(Exception error) => error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException;

    private sealed class AudioHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        internal AudioHandle(nint handle) : base(true) => SetHandle(handle);
        protected override bool ReleaseHandle() { CloseNative(handle); return true; }
    }
    [DllImport(Library, EntryPoint = "hk_mac_audio_list")]
    private static extern int ListNative(Device device);
    [DllImport(Library, EntryPoint = "hk_mac_audio_authorization")]
    private static extern int AuthorizationNative();
    [DllImport(Library, EntryPoint = "hk_mac_audio_open")]
    private static extern nint OpenNative([MarshalAs(UnmanagedType.LPUTF8Str)] string uid, int playback,
        Disconnect disconnect, Cancelled cancelled, out int status);
    [DllImport(Library, EntryPoint = "hk_mac_audio_transfer")]
    private static extern unsafe int TransferNative(AudioHandle stream, short* pcm, int frames);
    [DllImport(Library, EntryPoint = "hk_mac_audio_stop")]
    private static extern void StopNative(AudioHandle stream);
    [DllImport(Library, EntryPoint = "hk_mac_audio_close")]
    private static extern void CloseNative(nint stream);
}
