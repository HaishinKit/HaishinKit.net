namespace HaishinKit.Mixer.Devices;

/// <summary>What a single scan observed for one kind of endpoint. Listing does not guarantee access.</summary>
public enum MediaDeviceDiscoveryStatus
{
    /// <summary>One or more choices and no reported problems.</summary>
    Found,
    /// <summary>No choices and no reported problems. This does not establish why a device is absent.</summary>
    Empty,
    /// <summary>Choices are present, but a provider, node or access check reported a problem.</summary>
    Partial,
    /// <summary>No choices and at least one reported problem.</summary>
    Unavailable
}

/// <summary>Portable reasons for endpoint and screen discovery diagnostics.</summary>
public enum MediaDeviceFailure
{
    /// <summary>A native library or entry point is missing or incompatible.</summary>
    LibraryMissing,
    /// <summary>The OS reported denied or restricted access.</summary>
    AccessDenied,
    /// <summary>The provider timed out.</summary>
    TimedOut,
    /// <summary>The platform or build does not support this operation.</summary>
    Unsupported,
    /// <summary>The provider reported an error without a more specific category.</summary>
    EnumerationFailed
}

/// <summary>One problem encountered during a scan. A fallback provider can still return choices.</summary>
/// <param name="Kind">The affected camera, microphone or speaker group.</param>
/// <param name="Backend">Name of the provider that reported the problem.</param>
/// <param name="Reason">Stable category for application decisions.</param>
/// <param name="Message">Diagnostic text for logs. It may include local paths.</param>
/// <param name="Error">Original exception when available.</param>
public sealed record MediaDeviceDiagnostic(MediaDeviceKind Kind, string Backend, MediaDeviceFailure Reason,
    string Message, Exception? Error = null);

/// <summary>One camera, microphone and speaker scan from <see cref="MediaDevices.DiscoverEndpoints"/>.</summary>
/// <param name="Devices">Choices from this scan, using the IDs accepted by <see cref="MediaDeviceSession"/>.</param>
/// <param name="Diagnostics">Problems tagged with the affected kind, including failed fallback attempts.</param>
public sealed record MediaDeviceDiscoveryResult(IReadOnlyList<MediaDevice> Devices,
    IReadOnlyList<MediaDeviceDiagnostic> Diagnostics)
{
    /// <summary>Summarizes the choices and diagnostics for a single endpoint kind.</summary>
    /// <param name="kind">Camera, Microphone or Speaker.</param>
    /// <returns>The observed status for this kind only.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The kind is outside this scan.</exception>
    public MediaDeviceDiscoveryStatus GetStatus(MediaDeviceKind kind)
    {
        if (kind is not (MediaDeviceKind.Camera or MediaDeviceKind.Microphone or MediaDeviceKind.Speaker))
            throw new ArgumentOutOfRangeException(nameof(kind));
        bool found = Devices.Any(device => device.Kind == kind);
        if (Diagnostics.Any(diagnostic => diagnostic.Kind == kind))
            return found ? MediaDeviceDiscoveryStatus.Partial : MediaDeviceDiscoveryStatus.Unavailable;
        return found ? MediaDeviceDiscoveryStatus.Found : MediaDeviceDiscoveryStatus.Empty;
    }
}
