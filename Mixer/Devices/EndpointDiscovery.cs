namespace HaishinKit.Mixer.Devices;

// Each scan owns its state. Backends can report a skipped node and continue the same scan.
internal sealed class EndpointDiscovery
{
    private readonly List<MediaDeviceDiagnostic> diagnostics = [];
    internal List<MediaDevice> Devices { get; } = [];
    internal MediaDeviceDiscoveryResult Result => new(Devices.AsReadOnly(), diagnostics.AsReadOnly());

    internal Exception? Probe(string backend, Action enumerate, params ReadOnlySpan<MediaDeviceKind> kinds)
    {
        try { enumerate(); return null; }
        catch (Exception error) when (error is not (OutOfMemoryException or OperationCanceledException))
        {
            foreach (var kind in kinds) Report(backend, kind, error);
            return error;
        }
    }

    internal void Report(string backend, MediaDeviceKind kind, Exception error)
    {
        var reason = Classify(error);
        diagnostics.Add(new(kind, backend, reason, error.Message, error));
    }

    // The ID is required to open a Windows endpoint. A failed label lookup still leaves it selectable.
    internal void AddWindowsEndpoint(string backend, MediaDeviceKind kind, string prefix, string? id, Func<string?> readName)
    {
        if (string.IsNullOrWhiteSpace(id))
            throw new IOException($"{backend} returned an empty endpoint ID.");
        string? name = null;
        Probe(backend, () => name = readName(), kind);
        Devices.Add(new(prefix + id, string.IsNullOrWhiteSpace(name) ? id : name, kind));
    }

    // The V4L2 probe returns a negative Linux errno. Non-camera nodes and unsupported
    // capture formats (ENOTSUP) are expected when scanning /dev/video*.
    internal void ReportV4L2(string path, int result)
    {
        if (result == -95) return;
        Report("V4L2", MediaDeviceKind.Camera, result switch
        {
            -1 or -13 => new UnauthorizedAccessException($"V4L2 probe denied for {path} (errno {-result})."), // EPERM, EACCES
            -110 => new TimeoutException($"V4L2 probe timed out for {path} (errno 110)."), // ETIMEDOUT
            _ => new IOException($"V4L2 probe failed for {path}: {new System.ComponentModel.Win32Exception(-result).Message} (errno {-result}).")
        });
    }

    internal void ProbeMac(MediaDeviceKind kind, Func<IEnumerable<MediaDevice>> enumerate, Func<int>? readStatus = null)
    {
        const string backend = "AVFoundation";
        void ListDevices() => Devices.AddRange(enumerate());
        var failure = kind == MediaDeviceKind.Camera
            ? Probe(backend, ListDevices, kind)
            : Probe("CoreAudio", ListDevices, kind, MediaDeviceKind.Speaker);
        // The two calls share a bridge, but a failed list or missing list export
        // does not prevent the authorization export from reporting a refusal.
        if (readStatus == null || failure is DllNotFoundException or BadImageFormatException) return;
        Probe(backend, () =>
        {
            // AVAuthorizationStatus: restricted or denied. An undetermined state is not a refusal.
            if (readStatus() is 1 or 2)
                diagnostics.Add(new(kind, backend, MediaDeviceFailure.AccessDenied, $"{kind} access is restricted or denied."));
        }, kind);
    }

    internal static MediaDeviceFailure Classify(Exception error)
    {
        const int accessDenied = unchecked((int)0x80070005);
        for (Exception? cause = error; cause != null; cause = cause.InnerException)
        {
            if (cause is UnauthorizedAccessException || cause.HResult == accessDenied) return MediaDeviceFailure.AccessDenied;
            if (cause is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
                return MediaDeviceFailure.LibraryMissing;
            if (cause is TimeoutException) return MediaDeviceFailure.TimedOut;
            if (cause is PlatformNotSupportedException) return MediaDeviceFailure.Unsupported;
        }
        return MediaDeviceFailure.EnumerationFailed;
    }
}
