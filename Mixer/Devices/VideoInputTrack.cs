using HaishinKit.Mixer.Screens;

namespace HaishinKit.Mixer.Devices;

/// <summary>Owns one camera or screen capture and its latest owned frame. Call control methods serially outside capture callbacks.</summary>
public sealed class VideoInputTrack : IDisposable
{
    readonly MediaDeviceSession camera, screen;
    ScreenFrame? latest;
    MediaDevice? selected;
    bool disposed;

    /// <param name="width">Requested capture width in pixels for built-in sessions.</param>
    /// <param name="height">Requested capture height in pixels for built-in sessions.</param>
    /// <param name="frameRate">Requested frames per second for built-in sessions.</param>
    /// <param name="sessionFactory">Optional factory returning a new independent session for each requested kind. Sessions are owned by this track.</param>
    public VideoInputTrack(int width = 1280, int height = 720, int frameRate = 30,
        Func<MediaDeviceKind, Action<ScreenFrame>, MediaDeviceSession>? sessionFactory = null)
    {
        camera = sessionFactory?.Invoke(MediaDeviceKind.Camera, Receive) ?? MediaDeviceSession.Camera(Receive, width, height, frameRate);
        try { screen = sessionFactory?.Invoke(MediaDeviceKind.Screen, Receive) ?? MediaDeviceSession.Screen(Receive, width, height, frameRate); }
        catch { camera.DisposeAsync().AsTask().GetAwaiter().GetResult(); throw; }
    }
    void Receive(ScreenFrame frame) => Volatile.Write(ref latest, frame);

    public ScreenFrame? Read(MediaDevice? device)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (device is not null && device.Kind is not (MediaDeviceKind.Camera or MediaDeviceKind.Screen))
            throw new ArgumentException("Choose camera or screen.", nameof(device));
        if (device != selected)
        {
            camera.SwitchAsync(null).GetAwaiter().GetResult();
            screen.SwitchAsync(null).GetAwaiter().GetResult();
            Volatile.Write(ref latest, null);
            selected = null;
            if (device != null)
                (device.Kind == MediaDeviceKind.Screen ? screen : camera).SwitchAsync(device).GetAwaiter().GetResult();
            selected = device;
        }
        if (camera.Completion.IsFaulted) camera.Completion.GetAwaiter().GetResult();
        if (screen.Completion.IsFaulted) screen.Completion.GetAwaiter().GetResult();
        return Volatile.Read(ref latest);
    }
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try { screen.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
        finally { camera.DisposeAsync().AsTask().GetAwaiter().GetResult(); Volatile.Write(ref latest, null); }
    }
}
