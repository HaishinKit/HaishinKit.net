using System.Runtime.InteropServices;
using HaishinKit.Mixer.Audio;
using Microsoft.Win32.SafeHandles;

namespace HaishinKit.Mixer.Devices;

/// <summary>macOS CoreAudio endpoints and bounded 48 kHz stereo PCM16 device streams.</summary>
internal static class MacAudio
{
    private const string Library = "hkmacaudio";
    private const string InputPrefix = "mac-audio-in:";
    internal const string OutputPrefix = "mac-audio-out:";
    private delegate void Device([MarshalAs(UnmanagedType.LPUTF8Str)] string id,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int playback);
    private delegate void OutputUid([MarshalAs(UnmanagedType.LPUTF8Str)] string uid);
    private delegate void Disconnect();
    private delegate int Cancelled();

    internal static IReadOnlyList<MediaDevice> EnumerateDevices()
    {
        var devices = new List<MediaDevice>();
        int result = ListNative((id, name, playback) =>
        {
            if (!string.IsNullOrWhiteSpace(id))
                devices.Add(new(id, name, playback != 0 ? MediaDeviceKind.Speaker : MediaDeviceKind.Microphone));
        });
        if (result != 0) throw new IOException($"CoreAudio device discovery failed ({result}).");
        return devices;
    }

    // Enumeration order is only a display preference. A failed lookup must never select another speaker.
    internal static string ResolveDefaultOutput(IReadOnlyList<MediaDevice> devices)
    {
        string? uid = null;
        int status;
        try { status = DefaultOutputNative(value => uid = value); }
        catch (Exception error) when (Missing(error))
        {
            throw new IOException("Rebuild libhkmacaudio.dylib to resolve the CoreAudio default output.", error);
        }
        if (status != 0) throw new IOException($"CoreAudio default output lookup failed ({status}).");
        string id = OutputPrefix + uid;
        if (string.IsNullOrWhiteSpace(uid) || !devices.Any(d => d.Kind == MediaDeviceKind.Speaker && d.Id == id))
            throw new IOException("The CoreAudio default output does not identify an available speaker.");
        return id;
    }

    /// <summary>Permission status without requesting access: 0 undetermined, 1 restricted, 2 denied, 3 authorized.</summary>
    internal static int MicrophoneAuthorization => OperatingSystem.IsMacOS() ? AuthorizationNative() : -1;

    internal static void Read(string id, Action<short[]> receive, CancellationToken cancellation) =>
        ReadSession(id, receive, cancellation, reuseBuffer: false);

    internal static unsafe void ReadSession(string id, Action<short[]> receive, CancellationToken cancellation, bool reuseBuffer)
    {
        ArgumentNullException.ThrowIfNull(receive);
        StreamAudio(id, false, cancellation, (stream, notification) =>
        {
            MicrophoneTimeout.ReadBlocks(receive, cancellation, pcm =>
            {
                int result;
                fixed (short* samples = pcm) result = TransferNative(stream, samples, pcm.Length / 2);
                if (result == 0) return false;
                CheckTransfer(result);
                return true;
            }, () => StopNative(stream), TimeProvider.System, notification.Token, reuseBuffer);
        });
    }

    /// <remarks>The provider runs on the owning worker and must honor its cancellation token.</remarks>
    internal static unsafe void Play(string id, Func<CancellationToken, short[]> next, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(next);
        if (id == MediaDevices.DefaultMac)
        {
            cancellation.ThrowIfCancellationRequested();
            try { id = ResolveDefaultOutput(EnumerateDevices()); }
            catch (Exception error) when (Missing(error)) { throw BridgeError(error); }
        }
        StreamAudio(id, true, cancellation, (stream, notification) =>
        {
            int Write(short[] pcm, int offset, int frames, int timeoutMs)
            {
                fixed (short* samples = &pcm[offset])
                    return timeoutMs == 0 ? TransferNative(stream, samples, frames) :
                        WriteNative(stream, samples, frames, timeoutMs);
            }
            notification.RunBlocking(next, "CoreAudio", Write, maxFrames: 960);
        });
    }

    private static void StreamAudio(string id, bool playback, CancellationToken cancellation,
        Action<AudioHandle, SpeakerSource.DeviceDisconnect> transfer)
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("macOS audio devices require macOS.");
        cancellation.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        string prefix = playback ? OutputPrefix : InputPrefix;
        if (!id.StartsWith(prefix, StringComparison.Ordinal) || id.Length == prefix.Length || id.Contains('\0'))
            throw new ArgumentException("Choose a macOS endpoint returned by MediaDevices.ListDevices().", nameof(id));
        using var link = SpeakerSource.LinkDevice(cancellation, playback, out var stopped);
        var notification = new SpeakerSource.DeviceDisconnect(cancellation, playback, stopped);
        Disconnect disconnect = notification.Notify;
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
        catch (Exception error) when (Missing(error)) { throw BridgeError(error); }
        try
        {
            using var registration = cancellation.Register(() => StopNative(stream));
            transfer(stream, notification);
        }
        catch (OperationCanceledException) when (stopped.IsCancellationRequested) { }
        finally
        {
            // Native close waits for in-flight disconnect callbacks before their delegates can be collected.
            stream.Dispose();
            GC.KeepAlive(disconnect);
            GC.KeepAlive(cancelled);
            notification.WaitAfterClose();
        }
        notification.ThrowDisconnected("The selected macOS audio endpoint stopped or changed configuration.");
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
    private static IOException BridgeError(Exception error) =>
        new("Build and place libhkmacaudio.dylib beside the macOS application.", error);

    private sealed class AudioHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        internal AudioHandle(nint handle) : base(true) => SetHandle(handle);
        protected override bool ReleaseHandle() { CloseNative(handle); return true; }
    }
    [DllImport(Library, EntryPoint = "hk_mac_audio_list")]
    private static extern int ListNative(Device device);
    [DllImport(Library, EntryPoint = "hk_mac_audio_default_output")]
    private static extern int DefaultOutputNative(OutputUid uid);
    [DllImport(Library, EntryPoint = "hk_mac_audio_authorization")]
    private static extern int AuthorizationNative();
    [DllImport(Library, EntryPoint = "hk_mac_audio_open")]
    private static extern nint OpenNative([MarshalAs(UnmanagedType.LPUTF8Str)] string uid, int playback,
        Disconnect disconnect, Cancelled cancelled, out int status);
    [DllImport(Library, EntryPoint = "hk_mac_audio_transfer")]
    private static extern unsafe int TransferNative(AudioHandle stream, short* pcm, int frames);
    [DllImport(Library, EntryPoint = "hk_mac_audio_write")]
    private static extern unsafe int WriteNative(AudioHandle stream, short* pcm, int frames, int timeoutMs);
    [DllImport(Library, EntryPoint = "hk_mac_audio_stop")]
    private static extern void StopNative(AudioHandle stream);
    [DllImport(Library, EntryPoint = "hk_mac_audio_close")]
    private static extern void CloseNative(nint stream);
}
