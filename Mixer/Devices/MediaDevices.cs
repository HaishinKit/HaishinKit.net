#if WINDOWS
using HaishinKit.Mixer.Devices.MediaFoundation;
using HaishinKit.Mixer.Devices.Wasapi;
using HaishinKit.Mixer.Devices.WindowsGraphicsCapture;
#endif

namespace HaishinKit.Mixer.Devices;

/// <summary>A null Screens means the base discovery failed. An empty list is a successful
/// scan with no choices. FailedTargets identifies optional groups retained from the last scan.</summary>
public sealed record ScreenRefreshResult(IReadOnlyList<MediaDevice>? Screens, ScreenTargetKind FailedTargets = ScreenTargetKind.None);

/// <summary>Discover screen, camera and audio endpoints on a worker thread (MTA on Windows).</summary>
public static class MediaDevices
{
    /// <summary>Returns the choices present in the supplied device list. Opening a choice can
    /// still require permission. Use ListScreensAsync to include optional X11 sources.</summary>
    public static ScreenTargetKind GetScreenTargets(IEnumerable<MediaDevice> devices)
    {
        ArgumentNullException.ThrowIfNull(devices);
        var targets = ScreenTargetKind.None;
        foreach (var device in devices) targets |= device.ScreenTarget;
        return targets;
    }

    /// <summary>Lists screen sources without opening a session or requesting permission.
    /// Keep the returned window object for SwitchAsync. Window IDs are not persistent.</summary>
    public static IReadOnlyList<MediaDevice> ListScreens() => ListScreensCore(false);

    /// <summary>Refreshes the synchronous screen list. Null means discovery failed and the
    /// previous list should be retained. Optional X11 displays and windows are queried separately.</summary>
    public static IReadOnlyList<MediaDevice>? TryRefreshScreens()
    {
        try { return ListScreensCore(true); }
        catch (Exception e) when (e is IOException or EntryPointNotFoundException or DllNotFoundException) { return null; }
    }

    private static IReadOnlyList<MediaDevice> ListScreensCore(bool refreshing)
    {
#if WINDOWS
        return WgcInterop.Supported() ? [WindowsScreenCapture.Device, .. WindowsScreenCapture.ListDisplays(refreshing), .. WindowsScreenCapture.ListWindows(refreshing)] : [];
#else
        if (OperatingSystem.IsMacOS())
        {
            var devices = refreshing ? MacCapture.RefreshScreens() : MacCapture.ListDevices();
            return [.. DesktopCapture.ListMacDevices(), .. devices.Where(device => device.Kind == MediaDeviceKind.Screen)];
        }
        return DesktopCapture.IsAvailable ? DesktopCapture.ListDevices() : [];
#endif
    }

    /// <summary>Whether an additional async scan can discover choices omitted by ListDevices.</summary>
    public static bool HasDeferredScreenDiscovery =>
#if WINDOWS
        false;
#else
        X11WindowCapture.IsAvailable;
#endif

    /// <summary>Whether individual screens or windows can be refreshed outside an OS picker.</summary>
    public static bool CanRefreshScreens =>
#if WINDOWS
        OperatingSystem.IsWindowsVersionAtLeast(10, 0, 18362);
#else
        OperatingSystem.IsMacOS() || HasDeferredScreenDiscovery;
#endif

    /// <summary>Also discovers optional RandR displays and XComposite windows on X11. Supply the previous
    /// result to reuse unchanged window objects. Failed optional groups are omitted.</summary>
    public static async Task<IReadOnlyList<MediaDevice>> ListScreensAsync(IEnumerable<MediaDevice>? previous = null) =>
        (await DiscoverScreensAsync(false, [], previous?.ToArray() ?? []).ConfigureAwait(false)).Screens!;

    /// <summary>Refreshes all screen choices, retaining only failed optional groups from previous.
    /// Pass bound windows that disappeared in an earlier scan as unlistedWindows to preserve their
    /// identity on return without making them selectable during a failed scan.</summary>
    public static Task<ScreenRefreshResult> RefreshScreensAsync(IEnumerable<MediaDevice> previous,
        IEnumerable<MediaDevice>? unlistedWindows = null)
    {
        ArgumentNullException.ThrowIfNull(previous);
        var snapshot = previous.ToArray();
        return DiscoverScreensAsync(true, snapshot, unlistedWindows == null ? snapshot : [.. snapshot, .. unlistedWindows]);
    }

    private static async Task<ScreenRefreshResult> DiscoverScreensAsync(bool refresh,
        MediaDevice[] previous, MediaDevice[] known)
    {
        var devices = await Task.Run(() => refresh ? TryRefreshScreens() : ListScreens()).ConfigureAwait(false);
#if !WINDOWS
        if (devices != null && HasDeferredScreenDiscovery)
        {
            var displays = DesktopCapture.TryListX11DisplaysAsync();
            IReadOnlyList<MediaDevice>? windows = null;
            try { windows = await X11WindowCapture.ListWindowsAsync(known).ConfigureAwait(false); }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException
                or IOException or TimeoutException or InvalidOperationException)
            {
                // A failed XComposite query must not hide a usable desktop or RandR monitors.
            }
            return MergeScreenChoices(devices, previous, await displays.ConfigureAwait(false), windows);
        }
#endif
        return new(devices);
    }

    private static ScreenRefreshResult MergeScreenChoices(IReadOnlyList<MediaDevice> devices,
        MediaDevice[] previous, IReadOnlyList<MediaDevice>? displays, IReadOnlyList<MediaDevice>? windows) =>
        new([.. devices,
             .. displays ?? previous.Where(d => d.ScreenTarget == ScreenTargetKind.Display),
             .. windows ?? previous.Where(d => d.ScreenTarget == ScreenTargetKind.Window)],
            (displays == null ? ScreenTargetKind.Display : ScreenTargetKind.None) |
            (windows == null ? ScreenTargetKind.Window : ScreenTargetKind.None));

    internal const string DefaultPipeWire = "default:pw";
    internal const string DefaultPulseAudio = "default:pulse";

    /// <summary>Returns a system output choice for the device snapshot, if available.
    /// The backend resolves the output when the monitoring stream starts.</summary>
    public static MediaDevice? GetDefaultSpeaker(IReadOnlyList<MediaDevice> devices)
    {
        ArgumentNullException.ThrowIfNull(devices);
        if (OperatingSystem.IsWindows()) return new("default", "Default output", MediaDeviceKind.Speaker);
        if (OperatingSystem.IsMacOS())
            return devices.Any(d => d.Kind == MediaDeviceKind.Speaker && d.Id.StartsWith(MacAudio.OutputPrefix, StringComparison.Ordinal))
                ? new(MacAudio.DefaultOutput, "Default output", MediaDeviceKind.Speaker) : null;
        if (!OperatingSystem.IsLinux()) return null;
        var speakers = devices.Where(d => d.Kind == MediaDeviceKind.Speaker);
        if (speakers.Any(d => d.Id.StartsWith("pw:", StringComparison.Ordinal)))
            return new(DefaultPipeWire, "Default output", MediaDeviceKind.Speaker);
        if (speakers.Any(d => d.Id.StartsWith("pulse:", StringComparison.Ordinal)))
            return new(DefaultPulseAudio, "Default output", MediaDeviceKind.Speaker);
        return null;
    }

    public static IReadOnlyList<MediaDevice> ListDevices()
    {
#if WINDOWS
        return [.. ListScreens(), .. MediaFoundationCapture.ListDevices(), .. WasapiAudioOutput.ListDevices()];
#else
        if (OperatingSystem.IsMacOS())
            return [.. DesktopCapture.ListMacDevices(), .. MacCapture.ListDevices(), .. MacAudio.ListDevices()];
        var devices = ListScreens().ToList();
        if (!OperatingSystem.IsLinux()) return devices;
        try
        {
            foreach (var camera in V4L2Camera.ListDevices()) devices.Add(camera with { Id = "v4l2:" + camera.Id });
            devices.AddRange(Outputs.V4L2VirtualCameraConnector.ListDevices());
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or UnauthorizedAccessException)
        {
            // Audio-only deployments may omit the optional camera shim.
        }
        devices.AddRange(LinuxAudioDevices.Select(PipeWireAudio.ListDevices(), PulseAudio.ListDevices));
        return devices;
#endif
    }
}
