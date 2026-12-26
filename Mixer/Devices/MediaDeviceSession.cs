#if WINDOWS
using HaishinKit.Mixer.Devices.MediaFoundation;
using HaishinKit.Mixer.Devices.Wasapi;
using HaishinKit.Mixer.Devices.WindowsGraphicsCapture;
#endif
using HaishinKit.Mixer.Screens;
using HaishinKit.Mixer.Video;

namespace HaishinKit.Mixer.Devices;

/// <summary>Runs one device at a time on a dedicated worker. Dispose or switch from outside its callbacks.</summary>
/// <remarks>SwitchAsync waits for the previous device to release its handle before scheduling the next.
/// Observe Completion for asynchronous errors such as a disconnected device. Passing null stops the worker.</remarks>
public sealed class MediaDeviceSession : IAsyncDisposable
{
    private readonly MediaDeviceKind kind;
    private readonly Action<MediaDevice, CancellationToken> run;
    private readonly SemaphoreSlim gate = new(1);
    private CancellationTokenSource? stop;
    private volatile Task completion = Task.CompletedTask;
    private bool disposed;

    private MediaDeviceSession(MediaDeviceKind kind, Action<MediaDevice, CancellationToken> run)
    {
        this.kind = kind;
        this.run = run;
    }

    /// <summary>The current worker task. A requested stop is a normal completion.</summary>
    public Task Completion => completion;

    /// <summary>Produces independently owned NV12 frames. The selected mode can differ from the requested mode.</summary>
    /// <remarks>After setup, a ten-second wait for the first frame or a five-second wait after
    /// a callback returns faults <see cref="Completion"/> with a <see cref="TimeoutException"/>.</remarks>
    public static MediaDeviceSession Camera(Action<ScreenFrame> receive, int width = 640, int height = 360, int frameRate = 30)
    {
        ArgumentNullException.ThrowIfNull(receive);
        Nv12Size.ByteCount(width, height);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(frameRate);
        return new(MediaDeviceKind.Camera, (device, token) =>
        {
#if WINDOWS
            MediaFoundationCapture.ReadCamera(device, receive, token, (width, height, frameRate));
#else
            if (OperatingSystem.IsMacOS()) MacCapture.ReadCamera(device.Id, width, height, frameRate, receive, token);
            else V4L2Camera.Read(Id(device, "v4l2:"), width, height, frameRate, receive, token);
#endif
        });
    }

    /// <summary>Captures owned NV12 frames at 1280×720 on every platform.</summary>
    public static MediaDeviceSession Screen(Action<ScreenFrame> receive, int frameRate = 30)
        => Screen(receive, 1280, 720, frameRate);

    /// <summary>Captures at the source dimensions, rounded to even pixels for NV12.</summary>
    /// <remarks>Frame dimensions can change during capture. Windows and macOS scale the source
    /// down to fit within 8192 pixels per side.</remarks>
    public static MediaDeviceSession ScreenAtSourceSize(Action<ScreenFrame> receive, int frameRate = 30)
        => CreateScreen(receive, null, frameRate);

    /// <summary>Follows the source and limits each output side to maxDimension (even, 2–8192).
    /// Frames already within the limit pass through unchanged.</summary>
    public static MediaDeviceSession ScreenAtSourceSize(Action<ScreenFrame> receive, int frameRate, int maxDimension)
    {
        ArgumentNullException.ThrowIfNull(receive);
        if (maxDimension is < 2 or > 8192 || (maxDimension & 1) != 0)
            throw new ArgumentOutOfRangeException(nameof(maxDimension));
        return CreateScreen(frame => receive(FitScreen(frame, maxDimension)), null, frameRate);
    }

    private static ScreenFrame FitScreen(ScreenFrame frame, int limit)
    {
        int longest = Math.Max(frame.Width, frame.Height);
        if (longest <= limit) return frame;
        int Scale(int side) => Math.Max(2, 2 * (int)Math.Round((double)side * limit / (2 * longest)));
        int width = Scale(frame.Width), height = Scale(frame.Height);
        var pixels = GC.AllocateUninitializedArray<byte>(Nv12Size.ByteCount(width, height));
        var layer = new VideoLayer(frame.Pixels, frame.Width, frame.Height, 0, 0, width, height) { Format = frame.Format };
        new Nv12Compositor().Compose(width, height, [layer], pixels);
        return new ScreenFrame(pixels, width, height) { Format = frame.Format };
    }

    /// <summary>Captures a display, window or picker selection as owned NV12 frames at the requested even size.
    /// Linux fits the source into that size with black borders, preserving its aspect ratio.</summary>
    public static MediaDeviceSession Screen(Action<ScreenFrame> receive, int width, int height, int frameRate = 30)
    {
        ValidateScreenSize(width, height);
        return CreateScreen(receive, (width, height), frameRate);
    }

    internal static void ValidateScreenSize(int width, int height)
    {
        if (width < 2 || (width & 1) != 0 || width > 8192) throw new ArgumentOutOfRangeException(nameof(width));
        if (height < 2 || (height & 1) != 0 || height > 8192) throw new ArgumentOutOfRangeException(nameof(height));
    }

    private static MediaDeviceSession CreateScreen(Action<ScreenFrame> receive, (int Width, int Height)? target, int frameRate)
    {
        ArgumentNullException.ThrowIfNull(receive);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(frameRate);
        return new(MediaDeviceKind.Screen, (device, token) =>
        {
#if WINDOWS
            WindowsScreenCapture.Read(device, target, frameRate, receive, token);
#else
            if (OperatingSystem.IsMacOS() && device.Id.StartsWith("mac-screen:", StringComparison.Ordinal))
            {
                if (target is { } size) MacCapture.ReadScreen(device, size.Width, size.Height, frameRate, receive, token);
                else MacCapture.ReadScreen(device, frameRate, receive, token);
            }
            else if (OperatingSystem.IsMacOS()) DesktopCapture.ReadMac(device.Id, target, frameRate, receive, token);
            else if (X11WindowCapture.IsWindow(device)) X11WindowCapture.Read(device, target, frameRate, receive, token);
            else DesktopCapture.Read(device.Id, target, frameRate, receive, token);
#endif
        });
    }

    /// <summary>Produces owned interleaved 48 kHz stereo PCM16 blocks.</summary>
    /// <remarks>After setup, a ten-second wait for the first PCM block or a five-second wait
    /// after a callback returns faults <see cref="Completion"/> with a <see cref="TimeoutException"/>.
    /// Silent blocks count as audio. Permission prompts and callback time are excluded.</remarks>
    public static MediaDeviceSession Microphone(Action<short[]> receive)
    {
        ArgumentNullException.ThrowIfNull(receive);
        return CreateMicrophone(receive, copy: null);
    }

    // The built-in mixer copies each block before the callback returns.
    internal static MediaDeviceSession MixerMicrophone(Action<ReadOnlySpan<short>> copy) =>
        CreateMicrophone(pcm => copy(pcm), copy);

    private static MediaDeviceSession CreateMicrophone(Action<short[]> receive,
        Action<ReadOnlySpan<short>>? copy)
    {
        return new(MediaDeviceKind.Microphone, (device, token) =>
        {
#if WINDOWS
            MediaFoundationCapture.ReadMicrophone(device, copy ?? (pcm => receive(pcm.ToArray())), token);
#else
            if (OperatingSystem.IsMacOS()) MacAudio.ReadSession(device.Id, receive, token, reuseBuffer: copy != null);
            else if (device.Id.StartsWith("pw:", StringComparison.Ordinal))
                PipeWireAudio.Read(Id(device, "pw:"), receive, token, TimeProvider.System, reuseBuffer: copy != null);
            else if (copy != null) PulseAudio.ReadSession(Id(device, "pulse:"), copy, token);
            else PulseAudio.Read(Id(device, "pulse:"), receive, token);
#endif
        });
    }

    /// <summary>Runs a host microphone on a device-session worker. Supply 48 kHz stereo PCM16
    /// blocks serially and honor cancellation.</summary>
    public static MediaDeviceSession Microphone(Action<short[]> receive,
        Action<MediaDevice, Action<short[]>, CancellationToken> renderer)
    {
        ArgumentNullException.ThrowIfNull(receive);
        ArgumentNullException.ThrowIfNull(renderer);
        return new(MediaDeviceKind.Microphone, (device, token) => renderer(device, receive, token));
    }

    /// <summary>Consumes interleaved 48 kHz stereo PCM16 on a selected speaker or the default output.</summary>
    /// <param name="next">Return a nonempty array of left/right sample pairs. A blocking source must
    /// honor the supplied token. The array may be reused on the next call.</param>
    /// <remarks>The device writes each block in order, splitting it as needed, before requesting
    /// another block. A stop can discard the unwritten remainder. A null, empty or odd-length block
    /// faults <see cref="Completion"/> with an <see cref="ArgumentException"/>.
    /// If a pending write makes no progress for three seconds, the worker reports an
    /// <see cref="IOException"/> with an inner <see cref="TimeoutException"/>. This excludes
    /// time spent waiting for <paramref name="next"/> and requires an updated native bridge
    /// on PipeWire and CoreAudio.</remarks>
    public static MediaDeviceSession Speaker(Func<CancellationToken, short[]> next)
    {
        ArgumentNullException.ThrowIfNull(next);
#if WINDOWS
        return new(MediaDeviceKind.Speaker, (device, token) =>
            WasapiAudioOutput.Play(device.Id == MediaDevices.DefaultWasapi ? null : Id(device, WasapiAudioOutput.Prefix), next, token));
#else
        return new(MediaDeviceKind.Speaker, (device, token) =>
        {
            if (OperatingSystem.IsMacOS()) MacAudio.Play(device.Id, next, token);
            else if (device.Id == MediaDevices.DefaultPipeWire) PipeWireAudio.PlayDefault(next, token);
            else if (device.Id == MediaDevices.DefaultPulseAudio) PulseAudio.Play(null, next, token);
            else if (device.Id.StartsWith("pw:", StringComparison.Ordinal))
                PipeWireAudio.Play(Id(device, "pw:"), next, token);
            else PulseAudio.Play(Id(device, "pulse:"), next, token);
        });
#endif
    }

    /// <summary>Runs a host-provided PCM renderer on a device-session worker. The renderer must honor cancellation.</summary>
    public static MediaDeviceSession Speaker(Func<CancellationToken, short[]> next,
        Action<MediaDevice, Func<CancellationToken, short[]>, CancellationToken> renderer)
    {
        ArgumentNullException.ThrowIfNull(next); ArgumentNullException.ThrowIfNull(renderer);
        return new(MediaDeviceKind.Speaker, (device, token) => renderer(device, next, token));
    }

    /// <summary>Runs a host-provided camera or screen renderer. The renderer must honor cancellation and supply owned frames.</summary>
    public static MediaDeviceSession Video(MediaDeviceKind kind, Action<ScreenFrame> receive,
        Action<MediaDevice, Action<ScreenFrame>, CancellationToken> renderer)
    {
        if (kind is not (MediaDeviceKind.Camera or MediaDeviceKind.Screen)) throw new ArgumentException("Choose camera or screen.", nameof(kind));
        ArgumentNullException.ThrowIfNull(receive); ArgumentNullException.ThrowIfNull(renderer);
        return new(kind, (device, token) => renderer(device, receive, token));
    }

    private static string Id(MediaDevice device, string prefix) =>
        device.Id.StartsWith(prefix, StringComparison.Ordinal) && device.Id.Length > prefix.Length
            ? device.Id[prefix.Length..] : throw new ArgumentException("Choose a device from MediaDevices.ListDevices().");

    /// <summary>Stops the previous worker before starting the selected device. Pass null to stop.</summary>
    /// <exception cref="AggregateException">A session cancellation callback failed. The worker has
    /// exited and no replacement was started. You can retry the switch.</exception>
    public Task SwitchAsync(MediaDevice? device) => ChangeAsync(device, false);

    /// <summary>Stops the worker and releases the session. Repeated calls are safe.</summary>
    /// <exception cref="AggregateException">A session cancellation callback failed during shutdown.
    /// The session is still disposed.</exception>
    public ValueTask DisposeAsync() => new(ChangeAsync(null, true));

    private async Task ChangeAsync(MediaDevice? device, bool dispose)
    {
        if (device != null && (device.Kind != kind || string.IsNullOrWhiteSpace(device.Id) || device.Id.Contains('\0')))
            throw new ArgumentException("Device kind or identifier is invalid.", nameof(device));
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (dispose && disposed) return;
            ObjectDisposedException.ThrowIf(disposed, this);
            disposed = dispose;
            if (stop != null)
            {
                try { await stop.CancelAsync().ConfigureAwait(false); }
                finally
                {
                    // Even a failed cancellation callback must leave the worker time to release
                    // its device. Keep worker failures on the caller's saved Completion task.
                    await completion.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    stop.Dispose();
                    stop = null;
                    completion = Task.CompletedTask;
                }
            }
            if (device == null) return;
            stop = new();
            var token = stop.Token;
            completion = Task.Factory.StartNew(() =>
            {
                try { if (!token.IsCancellationRequested) run(device, token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        finally { gate.Release(); }
    }
}
