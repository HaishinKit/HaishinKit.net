namespace HaishinKit.Mixer.Devices;

/// <summary>Capture identity ignores display names without changing MediaDevice record equality.</summary>
internal sealed class VideoInputIdentity : IEqualityComparer<MediaDevice>
{
    internal static readonly VideoInputIdentity Instance = new();

    public bool Equals(MediaDevice? x, MediaDevice? y)
    {
        if (ReferenceEquals(x, y)) return true;
        if (x is null || y is null || x.Kind != y.Kind || !string.Equals(x.Id, y.Id, StringComparison.Ordinal))
            return false;
        if (x.Kind != MediaDeviceKind.Screen) return true;

        // A copied record lacks the original discovery object's window registration.
        if (x.Id?.StartsWith(MacCapture.WindowPrefix, StringComparison.Ordinal) == true)
            return MacCapture.SameWindow(x, y);
        if (x.Id?.StartsWith("window:", StringComparison.Ordinal) != true) return true;
#if WINDOWS
        return WindowsGraphicsCapture.WindowsScreenCapture.SameWindow(x, y);
#else
        return X11WindowCapture.SameWindow(x, y);
#endif
    }

    public int GetHashCode(MediaDevice device) => HashCode.Combine(device.Kind, device.Id);
}
