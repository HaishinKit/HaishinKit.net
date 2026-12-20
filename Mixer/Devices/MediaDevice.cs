namespace HaishinKit.Mixer.Devices;

public enum MediaDeviceKind { Camera, Microphone, Speaker, Screen, VirtualCamera }

/// <summary>Screen choices exposed in a discovery snapshot. A picker delegates the final
/// selection to the OS and does not imply that individual windows or displays can be listed.</summary>
[Flags]
public enum ScreenTargetKind
{
    None = 0,
    Desktop = 1,
    Display = 2,
    Window = 4,
    Picker = 8,
    MultipleDisplayPicker = 16
}

/// <summary>A device identifier is opaque and scoped to its kind and backend.</summary>
public sealed record MediaDevice(string Id, string Name, MediaDeviceKind Kind)
{
    /// <summary>The type of this screen choice, or None for other or unknown devices.</summary>
    public ScreenTargetKind ScreenTarget => Kind != MediaDeviceKind.Screen ? ScreenTargetKind.None : Id switch
    {
        null => ScreenTargetKind.None,
        "win:desktop" or "mac-screen:desktop" or "x11" => ScreenTargetKind.Desktop,
        "portal" => ScreenTargetKind.Picker,
        "portal:multiple" => ScreenTargetKind.MultipleDisplayPicker,
        _ when HasPrefix("win:display:") || HasPrefix("x11:display:") || HasPrefix("mac-screen:display:") => ScreenTargetKind.Display,
        _ when HasPrefix("window:") || HasPrefix("mac-screen:window:") => ScreenTargetKind.Window,
        _ => ScreenTargetKind.None
    };

    private bool HasPrefix(string prefix) => Id.Length > prefix.Length && Id.StartsWith(prefix, StringComparison.Ordinal);

    public override string ToString() => Name;
}
