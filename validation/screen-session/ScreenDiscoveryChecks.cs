using HaishinKit.Mixer.Devices;
using static HaishinKit.Mixer.Devices.ScreenTargetKind;

internal static class ScreenDiscoveryChecks
{
    static MediaDevice Source(string id) => new(id, id, MediaDeviceKind.Screen);

    internal static async Task Synthetic()
    {
        var window = Source("window:id");
        foreach (var (root, monitor) in new[] { ("x11", "x11:display:DP-1"), ("win:desktop", "win:display:1") })
        {
            var desktop = Source(root);
            var display = Source(monitor);
            MediaDevice[] prior = [desktop, display, window];
            foreach (var failed in new[] { None, Display, Window, Display | Window })
            {
                var result = ScreenProbe.Merge(prior, new([desktop]),
                    ScreenProbe.Query("monitors", Display, () => failed.HasFlag(Display) ? throw new TimeoutException() : []),
                    ScreenProbe.Query("windows", Window, () => failed.HasFlag(Window) ? throw new UnauthorizedAccessException() : []));
                var (screens, targets) = result;
                if (targets != failed || screens == null ||
                    !screens.SequenceEqual(prior.Where(d => d == desktop || failed.HasFlag(d.ScreenTarget)), ReferenceEqualityComparer.Instance) ||
                    result.Diagnostics.Any(d => (d.Targets, d.Reason) is not
                        ((Display, MediaDeviceFailure.TimedOut) or (Window, MediaDeviceFailure.AccessDenied))) ||
                    result.Diagnostics.Aggregate(None, (all, d) => all | d.Targets) != failed)
                    throw new Exception("Failed display and window scans must retain only their own previous choices.");
            }
        }

        var replacement = Source("x11:display:DP-2");
        var error = new IOException("Failed to list windows.", new EntryPointNotFoundException());
        var missingWindows = await ScreenProbe.QueryAsync("XComposite", Window,
            () => Task.FromException<List<MediaDevice>>(error));
        var resultX11 = ScreenProbe.Merge([Source("x11:display:DP-1"), window],
            await ScreenProbe.QueryAsync("RandR", Display, () => Task.FromResult(new[] { replacement })), missingWindows);
        if (resultX11.Screens is not [var refreshed, var retained] || !ReferenceEquals(refreshed, replacement) ||
            !ReferenceEquals(retained, window) || resultX11.Diagnostics is not
                [{ Backend: "XComposite", Reason: MediaDeviceFailure.LibraryMissing, Error: var cause }] ||
            !ReferenceEquals(cause, error))
            throw new Exception("X11 partial refresh lost the successful scan, the retained window or the original cause.");

        const ScreenTargetKind direct = Desktop | Display | Window;
        var picker = Source("portal");
        MediaDevice[] mac = [Source("mac-screen:display:1"), Source("mac-screen:desktop"), Source("mac-screen:window:2")];
        var failedBridge = ScreenProbe.Query("macOS capture", direct, () => throw new IOException());
        var partial = ScreenProbe.Merge(mac, new([picker]), failedBridge);
        if (partial.Screens == null || !partial.Screens.SequenceEqual([picker, .. mac], ReferenceEqualityComparer.Instance) ||
            partial.FailedTargets != direct || partial.Diagnostics is not [{ Targets: direct, Reason: MediaDeviceFailure.EnumerationFailed }])
            throw new Exception("Combined scan failure must preserve the entire group and the independent picker.");
        Snapshot(partial, mac);
        var failedAll = ScreenProbe.Merge(mac, ScreenProbe.Query("picker", Picker, () => throw new DllNotFoundException()), failedBridge);
        if (failedAll.Screens != null || failedAll.FailedTargets != (direct | Picker) || failedAll.Diagnostics.Count != 2)
            throw new Exception("A total failure must tell the application to keep the previous list.");
        Snapshot(failedAll, mac);
        var empty = ScreenProbe.Merge(mac, ScreenProbe.Query("macOS capture", direct, () => []));
        if (empty.Screens is not [] || empty.FailedTargets != None || empty.Diagnostics.Count != 0)
            throw new Exception("An empty successful query must remove vanished devices without inferring a denial.");

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        try
        {
            await ScreenProbe.QueryAsync("windows", Window, () => Task.FromCanceled<MediaDevice[]>(cancellation.Token));
            throw new Exception("Cancellation was reported as failed discovery.");
        }
        catch (OperationCanceledException e) when (e.CancellationToken == cancellation.Token) { }
        Console.WriteLine("PASS: independent and combined failures, retained objects, empty scans and cancellation.");
    }

    internal static void Snapshot(ScreenRefreshResult result, IReadOnlyList<MediaDevice> prior)
    {
        if (result.FailedTargets != result.Diagnostics.Aggregate(None, (all, d) => all | d.Targets) ||
            result.Screens == null && result.Diagnostics.Count == 0 ||
            result.Screens?.Any(d => d.Kind != MediaDeviceKind.Screen) == true)
            throw new Exception("Unexpected screen refresh result.");
        // On total failure the caller keeps the list. Partial results include the failed groups.
        if (result.Screens is { } screens && prior.Any(device =>
            (device.ScreenTarget & result.FailedTargets) != None && !screens.Contains(device, ReferenceEqualityComparer.Instance)))
            throw new Exception("A partial refresh lost a previously listed device from a failed group.");
    }
}
