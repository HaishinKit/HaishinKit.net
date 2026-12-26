using HaishinKit.Codecs;

namespace HaishinKit.Mixer.Graphics;

/// <summary>The operation that could not complete during GPU startup or frame processing.</summary>
public enum GpuVideoStage
{
    /// <summary>Discovering selectable adapters.</summary>
    Enumeration,
    /// <summary>Applying a process-wide preference.</summary>
    Selection,
    /// <summary>Validating the canvas or opening the native device and surface pool.</summary>
    Initialization,
    /// <summary>Uploading an NV12 or P010 image or a layer's alpha plane.</summary>
    Upload,
    /// <summary>Opening the compositor or submitting a scene.</summary>
    Composition,
    /// <summary>Submitting layers with an alpha plane and rounded corners.</summary>
    MaskedComposition,
    /// <summary>Routing a completed GPU image to an individual output.</summary>
    Output,
    /// <summary>Downscaling a GPU image for one or more mixer renditions.</summary>
    Scaling
}

/// <summary>Portable reasons for an unavailable GPU operation.</summary>
public enum GpuVideoFailure
{
    /// <summary>Enumeration returned no hardware candidates.</summary>
    NoDevices,
    /// <summary>The requested opaque ID did not match a candidate.</summary>
    DeviceNotFound,
    /// <summary>A different preference is already bound for this process.</summary>
    SelectionLocked,
    /// <summary>The dimensions are odd or outside 2–8192 pixels.</summary>
    InvalidCanvas,
    /// <summary>A native library or entry point is missing or incompatible.</summary>
    LibraryMissing,
    /// <summary>The OS denied access to the device or its configuration.</summary>
    AccessDenied,
    /// <summary>The platform, device or driver does not support the operation.</summary>
    Unsupported,
    /// <summary>Native initialization or a test submission failed.</summary>
    InitializationFailed,
    /// <summary>The configured compositor or output requires packed input.</summary>
    PackedInputRequired,
    /// <summary>The image dimensions differ from the output dimensions.</summary>
    OutputSizeMismatch,
    /// <summary>A queued transform or SDR-to-HLG conversion requires packed input.</summary>
    OutputTransformRequired,
    /// <summary>The active encoder has no GPU input interface.</summary>
    EncoderRequiresPixels,
    /// <summary>The active encoder declined this GPU image in CanEncode.</summary>
    EncoderRejectedFrame,
    /// <summary>A GPU output requested packed input without specifying a reason.</summary>
    OutputRequestedReadback,
    /// <summary>The scene exceeds the native compositor's layer limit.</summary>
    LayerLimitExceeded,
    /// <summary>The host images and alpha planes exceed the upload budget for one scene.</summary>
    UploadBudgetExceeded,
    /// <summary>A previous failure or readback request temporarily delayed another attempt at this stage.</summary>
    RetryDeferred
}

/// <summary>A failure observed by one call. A composition failure can coexist with working surface handoff.</summary>
/// <param name="Stage">Operation that failed.</param>
/// <param name="Reason">Stable category for fallback decisions.</param>
/// <param name="Message">Diagnostic text for logs. Do not parse it for control flow.</param>
/// <param name="DeviceId">Requested ID during selection, or the explicit preference during probing. Null for automatic selection or standalone enumeration.</param>
/// <param name="Error">Original exception when available, including native error codes and inner exceptions.</param>
public sealed record GpuVideoDiagnostic(GpuVideoStage Stage, GpuVideoFailure Reason, string Message,
    string? DeviceId = null, Exception? Error = null)
{
    internal static GpuVideoDiagnostic From(GpuVideoStage stage, Exception error, string? deviceId) =>
        new(stage, Classify(error), error.Message, deviceId, error);

    internal static GpuVideoFailure Classify(Exception error)
    {
        const int accessDenied = unchecked((int)0x80070005);
        const int dxgiAccessDenied = unchecked((int)0x887A002B);
        const int dxgiUnsupported = unchecked((int)0x887A0004);
        // On Unix, UnauthorizedAccessException may wrap the underlying I/O error.
        for (Exception? cause = error; cause != null; cause = cause.InnerException)
        {
            if (cause is UnauthorizedAccessException || cause.HResult is accessDenied or dxgiAccessDenied)
                return GpuVideoFailure.AccessDenied;
            if (cause.HResult == dxgiUnsupported) return GpuVideoFailure.Unsupported;
#if HAISHINKIT_VULKAN
            if (cause is Silk.NET.Core.Loader.SymbolLoadingException) return GpuVideoFailure.LibraryMissing;
#endif
        }
        return CodecProbeResult.Classify(error) switch
        {
            CodecProbeStatus.LibraryMissing => GpuVideoFailure.LibraryMissing,
            CodecProbeStatus.Unsupported => GpuVideoFailure.Unsupported,
            _ => GpuVideoFailure.InitializationFailed
        };
    }
}
