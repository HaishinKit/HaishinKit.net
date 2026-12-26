#if WINDOWS
using HaishinKit.Mixer.Devices.MediaFoundation;
using HaishinKit.Mixer.Devices.Wasapi;
using HaishinKit.Mixer.Devices.WindowsGraphicsCapture;
#endif

namespace HaishinKit.Mixer.Devices;

/// <summary>One failed screen discovery query. A provider may enumerate several targets together.</summary>
/// <param name="Targets">Groups covered by this query. A combined failure cannot identify a single cause per group.</param>
/// <param name="Backend">Name of the provider or query.</param>
/// <param name="Reason">Portable failure category for application decisions.</param>
/// <param name="Message">Diagnostic text for logs. It may contain local paths or device identifiers.</param>
/// <param name="Error">Original exception when available.</param>
public sealed record ScreenRefreshDiagnostic(ScreenTargetKind Targets, string Backend, MediaDeviceFailure Reason,
    string Message, Exception? Error = null);

/// <summary>One screen refresh. Keep the previous list if all queries failed.</summary>
/// <param name="Screens">Current choices including retained groups, or null on total failure.
/// A successful empty group clears the previous choices for that group.</param>
/// <param name="FailedTargets">Groups that could not be refreshed, even if no previous choices existed.</param>
public sealed record ScreenRefreshResult(IReadOnlyList<MediaDevice>? Screens, ScreenTargetKind FailedTargets = ScreenTargetKind.None)
{
    /// <summary>Failures in provider order. A successful refresh has no diagnostics.</summary>
    public IReadOnlyList<ScreenRefreshDiagnostic> Diagnostics { get; init; } = [];
}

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
            var screens = refreshing ? MacCapture.RefreshScreens() :
                MacCapture.ListDevices().Where(device => device.Kind == MediaDeviceKind.Screen);
            return [.. DesktopCapture.ListMacDevices(), .. screens];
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
    public static async Task<IReadOnlyList<MediaDevice>> ListScreensAsync(IEnumerable<MediaDevice>? previous = null)
    {
        var known = previous?.ToArray() ?? [];
        var devices = await Task.Run(ListScreens).ConfigureAwait(false);
#if !WINDOWS
        if (HasDeferredScreenDiscovery)
            return (await DiscoverX11Async(new(devices), [], known).ConfigureAwait(false)).Screens!;
#endif
        return devices;
    }

    /// <summary>Refreshes screen choices on a worker thread without requesting access or starting capture.</summary>
    /// <param name="previous">Listed choices. Only failed groups retain their previous device objects.</param>
    /// <param name="unlistedWindows">Bound windows absent from the list. X11 uses them to recover identity
    /// on rediscovery. A failed query never makes these windows selectable.</param>
    /// <returns>The refreshed list, failed target groups and diagnostics. Keep the previous list if
    /// <see cref="ScreenRefreshResult.Screens"/> is null.</returns>
    public static Task<ScreenRefreshResult> RefreshScreensAsync(IEnumerable<MediaDevice> previous,
        IEnumerable<MediaDevice>? unlistedWindows = null)
    {
        ArgumentNullException.ThrowIfNull(previous);
        var snapshot = previous.ToArray();
        var known = unlistedWindows == null ? snapshot : [.. snapshot, .. unlistedWindows];
#if WINDOWS
        return Task.Run(() =>
        {
            const string backend = "Windows Graphics Capture";
            var desktop = ScreenProbe.Query(backend, DirectTargets, () => WgcInterop.Supported(strict: true)
                ? [WindowsScreenCapture.Device] : throw new PlatformNotSupportedException("Windows Graphics Capture is unavailable."));
            if (desktop.Diagnostic != null) return ScreenProbe.Merge(snapshot, desktop);
            return ScreenProbe.Merge(snapshot, desktop,
                ScreenProbe.Query(backend, ScreenTargetKind.Display, () => WindowsScreenCapture.ListDisplays(refreshing: true)),
                ScreenProbe.Query(backend, ScreenTargetKind.Window, () => WindowsScreenCapture.ListWindows(refreshing: true).ToArray()));
        });
#else
        return Task.Run(async () =>
        {
            if (OperatingSystem.IsMacOS())
                return ScreenProbe.Merge(snapshot, ProbeMacPicker(),
                    ScreenProbe.Query("macOS capture", DirectTargets, () => MacCapture.RefreshScreens(required: true)));

            if (HasDeferredScreenDiscovery)
            {
                var desktop = ScreenProbe.Query("X11", ScreenTargetKind.Desktop, DesktopCapture.RefreshDevices);
                return await DiscoverX11Async(desktop, snapshot, known).ConfigureAwait(false);
            }
            if (OperatingSystem.IsLinux() && DesktopCapture.Wayland)
                return ScreenProbe.Merge(snapshot, ScreenProbe.Query("Wayland portal",
                    ScreenTargetKind.Picker | ScreenTargetKind.MultipleDisplayPicker, DesktopCapture.RefreshDevices));
            return new ScreenRefreshResult([]);
        });
#endif
    }

    private const ScreenTargetKind DirectTargets = ScreenTargetKind.Desktop | ScreenTargetKind.Display | ScreenTargetKind.Window;

#if !WINDOWS
    private static ScreenProbe ProbeMacPicker() =>
        ScreenProbe.Query("ScreenCaptureKit picker", ScreenTargetKind.Picker, () => DesktopCapture.ListMacDevices(required: true));

    private static async Task<ScreenRefreshResult> DiscoverX11Async(ScreenProbe desktop,
        MediaDevice[] previous, MediaDevice[] known)
    {
        var groups = await Task.WhenAll(
            ScreenProbe.QueryAsync("RandR", ScreenTargetKind.Display, DesktopCapture.ListX11DisplaysAsync),
            ScreenProbe.QueryAsync("XComposite", ScreenTargetKind.Window, () => X11WindowCapture.ListWindowsAsync(known))
        ).ConfigureAwait(false);
        return ScreenProbe.Merge(previous, desktop, groups[0], groups[1]);
    }
#endif

    internal const string DefaultWasapi = "default";
    internal const string DefaultMac = "default:mac";
    internal const string DefaultPipeWire = "default:pw";
    internal const string DefaultPulseAudio = "default:pulse";

    /// <summary>Returns a system output choice without opening or querying a device.</summary>
    /// <param name="devices">The current device snapshot.</param>
    /// <returns>The Windows default, or a choice for a listed macOS or Linux speaker backend.
    /// Returns null if no backend applies. PipeWire takes precedence over PulseAudio.</returns>
    /// <remarks>The backend resolves the output each time playback starts. A choice does not
    /// guarantee a default exists. Observe <see cref="MediaDeviceSession.Completion"/> for failures.</remarks>
    public static MediaDevice? GetDefaultSpeaker(IReadOnlyList<MediaDevice> devices)
    {
        ArgumentNullException.ThrowIfNull(devices);
        bool HasSpeaker(string prefix) => devices.Any(d => d.Kind == MediaDeviceKind.Speaker && d.Id is { } id &&
            id.StartsWith(prefix, StringComparison.Ordinal) && !id.AsSpan(prefix.Length).IsWhiteSpace() && !id.Contains('\0'));
        string id;
        if (OperatingSystem.IsWindows()) id = DefaultWasapi;
        else if (OperatingSystem.IsMacOS() && HasSpeaker(MacAudio.OutputPrefix)) id = DefaultMac;
        else if (OperatingSystem.IsLinux() && HasSpeaker("pw:")) id = DefaultPipeWire;
        else if (OperatingSystem.IsLinux() && HasSpeaker("pulse:")) id = DefaultPulseAudio;
        else return null;
        return new(id, "Default output", MediaDeviceKind.Speaker);
    }

    /// <summary>Lists cameras, microphones and speakers with diagnostics for each kind.</summary>
    /// <remarks>Run on a worker thread (MTA on Windows). This does not request permission, start
    /// capture or play audio. Use <see cref="RefreshScreensAsync"/> for displays and windows.</remarks>
    /// <returns>Only the current choices and diagnostics. No previous choices are retained.</returns>
    public static MediaDeviceDiscoveryResult DiscoverEndpoints()
    {
        var scan = new EndpointDiscovery();
#if WINDOWS
        MediaFoundationCapture.Discover(scan);
        WasapiAudioOutput.Discover(scan);
#else
        if (OperatingSystem.IsMacOS())
        {
            scan.ProbeMac(MediaDeviceKind.Camera, MacCapture.ListCameras, () => MacCapture.CameraAuthorization);
            scan.ProbeMac(MediaDeviceKind.Microphone, MacAudio.EnumerateDevices, () => MacAudio.MicrophoneAuthorization);
            if (scan.Devices.Any(device => device.Kind == MediaDeviceKind.Speaker))
                scan.Probe("CoreAudio", () => MacAudio.ResolveDefaultOutput(scan.Devices), MediaDeviceKind.Speaker);
        }
        else if (OperatingSystem.IsLinux())
        {
            V4L2Devices.Linux.Discover(scan, includeOutputs: false);
            DiscoverLinuxAudio(scan);
        }
        else
        {
            foreach (var kind in new[] { MediaDeviceKind.Camera, MediaDeviceKind.Microphone, MediaDeviceKind.Speaker })
                scan.Report("Platform", kind, new PlatformNotSupportedException("No endpoint provider for this platform."));
        }
#endif
        return scan.Result;
    }

#if !WINDOWS
    private static void DiscoverLinuxAudio(EndpointDiscovery scan)
    {
        IReadOnlyList<MediaDevice> nodes = [];
        scan.Probe("PipeWire", () => nodes = PipeWireAudio.EnumerateDevices(),
            MediaDeviceKind.Microphone, MediaDeviceKind.Speaker);
        scan.Devices.AddRange(LinuxAudioDevices.Select(nodes, kinds => PulseAudio.Discover(scan, kinds)));
    }
#endif

    /// <summary>Lists all device kinds, including the synchronous screen choices. Use
    /// <see cref="DiscoverEndpoints"/> for camera, microphone and speaker diagnostics.</summary>
    /// <remarks>On Windows, screens precede the endpoint scan. A failed endpoint read or provider
    /// leaves the other choices in the list. On macOS the picker, combined camera and screen
    /// list, and audio list are independent. On Linux, camera and virtual camera probes
    /// share one list of V4L2 paths. A failed probe leaves the other choices available.</remarks>
    public static IReadOnlyList<MediaDevice> ListDevices()
    {
#if WINDOWS
        return [.. ListScreens(), .. DiscoverEndpoints().Devices];
#else
        var scan = new EndpointDiscovery();
        var devices = scan.Devices;
        if (OperatingSystem.IsMacOS())
        {
            // The combined capture query already includes cameras. Only DiscoverEndpoints
            // needs the separate authorization checks and camera-only query.
            devices.AddRange(ProbeMacPicker().Devices);
            scan.ProbeMac(MediaDeviceKind.Camera, MacCapture.ListDevices);
            scan.ProbeMac(MediaDeviceKind.Microphone, MacAudio.EnumerateDevices);
            return devices;
        }
        devices.AddRange(ListScreens());
        if (!OperatingSystem.IsLinux()) return devices;
        V4L2Devices.Linux.Discover(scan, includeOutputs: true);
        DiscoverLinuxAudio(scan);
        return devices;
#endif
    }
}
