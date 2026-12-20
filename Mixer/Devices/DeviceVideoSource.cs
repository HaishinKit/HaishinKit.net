using HaishinKit.Mixer.Screens;

namespace HaishinKit.Mixer.Devices;

/// <summary>A camera/screen source owning its device identity and capture lifetime, independently of logical track IDs.</summary>
public sealed class DeviceVideoSource : IDisposable
{
    readonly VideoInputTrack capture;
    public MediaDevice Device { get; }
    public string DeviceId => Device.Id;
    public DeviceVideoSource(MediaDevice device,int width=1280,int height=720,int frameRate=30)
    {
        Validate(device);
        Device=device;capture=new(width,height,frameRate);
    }
    /// <summary>Transfers ownership of an independently created capture track.</summary>
    public DeviceVideoSource(MediaDevice device,VideoInputTrack capture)
    {
        Validate(device);ArgumentNullException.ThrowIfNull(capture);
        Device=device;this.capture=capture;
    }
    static void Validate(MediaDevice device)
    {
        ArgumentNullException.ThrowIfNull(device);
        if(device.Kind is not (MediaDeviceKind.Camera or MediaDeviceKind.Screen))
            throw new ArgumentException("Choose a camera or screen source.",nameof(device));
    }
    /// <summary>Starts capture lazily and returns the latest owned frame. Frame scheduling/cache belongs to the track registry.</summary>
    public ScreenFrame? GetVideo(long frameIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(frameIndex);
        return capture.Read(Device);
    }
    public void Dispose()=>capture.Dispose();
}
