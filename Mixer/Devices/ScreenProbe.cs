namespace HaishinKit.Mixer.Devices;

// Keep each query isolated until all of its results are available. A failed query
// can cover several groups when a bridge exposes only one combined list.
internal readonly record struct ScreenProbe(IReadOnlyList<MediaDevice> Devices, ScreenRefreshDiagnostic? Diagnostic = null)
{
    internal static ScreenProbe Query(string backend, ScreenTargetKind targets, Func<IReadOnlyList<MediaDevice>> enumerate)
    {
        try { return new(enumerate()); }
        catch (Exception error) when (error is not (OperationCanceledException or OutOfMemoryException))
        {
            return Failure(backend, targets, error);
        }
    }

    internal static async Task<ScreenProbe> QueryAsync<T>(string backend, ScreenTargetKind targets, Func<Task<T>> enumerate)
        where T : IReadOnlyList<MediaDevice>
    {
        try { return new(await enumerate().ConfigureAwait(false)); }
        catch (Exception error) when (error is not (OperationCanceledException or OutOfMemoryException))
        {
            return Failure(backend, targets, error);
        }
    }

    private static ScreenProbe Failure(string backend, ScreenTargetKind targets, Exception error) =>
        new([], new(targets, backend, EndpointDiscovery.Classify(error), error.Message, error));

    internal static ScreenRefreshResult Merge(MediaDevice[] previous, params ReadOnlySpan<ScreenProbe> probes)
    {
        List<MediaDevice> devices = [];
        List<ScreenRefreshDiagnostic> diagnostics = [];
        var failed = ScreenTargetKind.None;
        bool succeeded = false;
        foreach (var probe in probes)
        {
            if (probe.Diagnostic is { } problem)
            {
                failed |= problem.Targets;
                diagnostics.Add(problem);
                foreach (var device in previous)
                    if ((device.ScreenTarget & problem.Targets) != 0) devices.Add(device);
            }
            else
            {
                devices.AddRange(probe.Devices);
                succeeded = true;
            }
        }
        return new(succeeded ? devices.AsReadOnly() : null, failed) { Diagnostics = diagnostics.AsReadOnly() };
    }
}
