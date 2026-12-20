namespace HaishinKit.Codecs;

/// <summary>Optional SDR or HLG controls exposed by a built-in encoder route, independent of the driver.</summary>
/// <remarks>These are SDK request limits. Probe the actual settings before publishing.
/// Live bitrate changes can still fail, for example if replacing a GPU session fails.</remarks>
public sealed record VideoEncoderOptions(bool SupportsH264Profile, bool SupportsH264Level,
    int MaxBFrames, int? FixedGopSeconds, bool SupportsLiveBitrate)
{
    /// <summary>H.264 profile IDC when the provider always uses one profile, e.g. Vulkan Video High.</summary>
    public int? FixedH264Profile { get; init; }

    /// <summary>Whether the SDK accepts an explicit request for a keyframe on the next input.
    /// Drivers and older native bridges may reject the request.</summary>
    public bool SupportsKeyFrameRequest { get; init; }

    internal bool RequiresReorderGop { get; init; }
    internal bool UsesNvencLevels { get; init; }

    internal static bool SupportsNvencLevel(uint level) =>
        level is 10 or 11 or 12 or 13 or 20 or 21 or 22 or 30 or 31 or 32 or
            40 or 41 or 42 or 50 or 51 or 52 or 60 or 61 or 62;

    /// <summary>Checks profile, level, B-frame and GOP overrides without loading native libraries.
    /// Geometry, bitrate, frame rate and transport compatibility still require validation.</summary>
    public bool SupportsOverrides(VideoEncoderSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.H264Profile is { } profile && profile != FixedH264Profile &&
            (!SupportsH264Profile || profile is not (66 or 77 or 100)))
            return false;
        if (settings.H264Level is { } level && (!SupportsH264Level ||
            !(UsesNvencLevels ? SupportsNvencLevel(level) : SupportsLevel(level))))
            return false;
        if (settings.MaxBFrames < 0 || settings.MaxBFrames > MaxBFrames ||
            settings.MaxBFrames > 0 && (settings.H264Profile == 66 ||
                RequiresReorderGop && (settings.GopSize is { } gop ? gop < 3 : settings.FrameRate < 2)))
            return false;
        return settings.GopSize is not { } frames || (frames is > 0 and <= int.MaxValue &&
            (FixedGopSeconds is not int seconds || frames == (long)settings.FrameRate * seconds));
    }

    // Media Foundation forwards level IDC to the MFT. The other bridges whitelist their values.
    internal static bool SupportsLevel(uint level) => OperatingSystem.IsWindows() ||
        level is 30 or 31 or 32 or 40 or 41 or 42 or 50 or 51 or 52 ||
        OperatingSystem.IsLinux() && level is 10 or 11 or 12 or 13 or 20 or 21 or 22;
}
