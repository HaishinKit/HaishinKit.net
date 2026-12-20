namespace HaishinKit.Mixer.Screens;

/// <summary>Capture settings for a browser layer. Defaults to five captures per second with an isolated, temporary profile.</summary>
public sealed record WebViewCaptureOptions
{
    public const int MinimumIntervalMs = 16;
    public const int MaximumIntervalMs = 10000;
    public const int DefaultIntervalMs = 200;

    /// <summary>Minimum time between snapshot starts. Rendering and decoding may take longer.</summary>
    public int CaptureIntervalMs { get; init; } = DefaultIntervalMs;

    /// <summary>Opt into a persistent browser profile. Use a unique ID per source and await disposal before reopening it.</summary>
    public Guid? PersistentProfileId { get; init; }

    /// <summary>Optional absolute application data root. WebKit manages its own storage.
    /// Chromium accepts this setting only with a persistent profile.</summary>
    public string? UserDataFolder { get; init; }

#if WINDOWS
    public static bool SupportsPersistentProfiles => OperatingSystem.IsWindows();
    public static bool SupportsUserDataFolder => OperatingSystem.IsWindows();
#else
    public static bool SupportsPersistentProfiles => OperatingSystem.IsLinux() || OperatingSystem.IsMacOSVersionAtLeast(14);
    public static bool SupportsUserDataFolder => OperatingSystem.IsLinux();
#endif

    public void Validate()
    {
        if (CaptureIntervalMs is < MinimumIntervalMs or > MaximumIntervalMs)
            throw new ArgumentOutOfRangeException(nameof(CaptureIntervalMs));
        if (PersistentProfileId == Guid.Empty)
            throw new ArgumentException("A profile identifier must be nonempty.", nameof(PersistentProfileId));
        if (PersistentProfileId.HasValue && !SupportsPersistentProfiles)
            throw new PlatformNotSupportedException("Persistent browser profiles are unavailable on this platform.");
        if (UserDataFolder is null) return;
        if (!SupportsUserDataFolder)
            throw new PlatformNotSupportedException("The platform manages the website data location.");
        if (!Path.IsPathFullyQualified(UserDataFolder))
            throw new ArgumentException("An absolute user data directory is required.", nameof(UserDataFolder));
        if (OperatingSystem.IsLinux() && !PersistentProfileId.HasValue)
            throw new ArgumentException("Chromium requires a persistent profile to select its directory.", nameof(UserDataFolder));
    }
}
