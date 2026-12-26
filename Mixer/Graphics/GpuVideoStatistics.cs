namespace HaishinKit.Mixer.Graphics;

/// <summary>SDK-wide GPU video activity since load. Read two snapshots to measure an interval.</summary>
/// <remarks>Each counter is atomic. A snapshot can span concurrent frame submissions and includes probes.
/// Counts describe specific SDK operations. They cannot detect copies inside a driver, codec, or application.
/// A single picture can contribute to several counters. Always dispose playback decoders to release their budgets.</remarks>
public sealed class GpuVideoStatistics
{
    private GpuVideoStatistics() { }

    /// <summary>Reads the current counters without resetting other consumers' measurements.</summary>
    public static GpuVideoStatistics Capture() => new();

    /// <summary>MixGpuVideo scenes forwarded with the original opaque canvas image, before output handling.</summary>
    public long MixerPassthroughFrames { get; } = Interlocked.Read(ref GpuVideoCounters.MixerPassthroughFrames);
    /// <summary>MixGpuVideo scenes submitted with a newly composed GPU image, before output handling.</summary>
    public long MixerComposedFrames { get; } = Interlocked.Read(ref GpuVideoCounters.MixerComposedFrames);
    /// <summary>Accepted native submissions by mixer output, including previews. Skipped outputs are excluded.</summary>
    public long MixerDirectSubmissions { get; } = Interlocked.Read(ref GpuVideoCounters.MixerDirectSubmissions);
    /// <summary>Successful GPU inputs submitted by mixer encoders, including renditions.</summary>
    public long EncoderSubmissions { get; } = Interlocked.Read(ref GpuVideoCounters.EncoderSubmissions);
    /// <summary>Successful readbacks shared by one or more outputs in a mixer delivery.</summary>
    public long MixerOutputReadbacks { get; } = Interlocked.Read(ref GpuVideoCounters.MixerOutputReadbacks);
    /// <summary>Native scenes staged as host layers for packed composition, once per nonempty scene.</summary>
    public long MixerCompositionFallbacks { get; } = Interlocked.Read(ref GpuVideoCounters.MixerCompositionFallbacks);
    /// <summary>Frames composed on CPU after automatic Vulkan fallback. See VideoCompositor.FallbackDiagnostic.</summary>
    public long AutomaticCpuFrames { get; } = Interlocked.Read(ref GpuVideoCounters.AutomaticCpuFrames);
    /// <summary>Full pictures copied to host pixels by SDK GPU frames or the packed Vulkan compositor.</summary>
    public long FrameReadbacks { get; } = Interlocked.Read(ref GpuVideoCounters.FrameReadbacks);
    /// <summary>Full host pictures uploaded to native surfaces or copied to Vulkan input buffers.</summary>
    public long FrameUploads { get; } = Interlocked.Read(ref GpuVideoCounters.FrameUploads);
    /// <summary>Subset of uploads whose source is a successful playback readback with preserved image identity.</summary>
    public long PlaybackReuploads { get; } = Interlocked.Read(ref GpuVideoCounters.PlaybackReuploads);
    /// <summary>Explicit D3D11 and Vulkan device copies, one per picture regardless of plane count.
    /// Excludes staging for host access, shader dispatches and transfers hidden inside native libraries.</summary>
    public long GpuCopies { get; } = Interlocked.Read(ref GpuVideoCounters.GpuCopies);
    /// <summary>Playback images replaced with black after a failed readback.</summary>
    public long PlaybackReadbackFailures { get; } = Interlocked.Read(ref GpuVideoCounters.PlaybackReadbackFailures);
    /// <summary>Unread GPU images replaced by newer preview pictures. Clear and shutdown are excluded.</summary>
    public long PreviewReplacements { get; } = Interlocked.Read(ref GpuVideoCounters.PreviewReplacements);
    /// <summary>GPU packets declined by a closed or full send queue, or discarded during shutdown.</summary>
    public long QueueDrops { get; } = Interlocked.Read(ref GpuVideoCounters.QueueDrops);
    /// <summary>Current packed byte budget occupied by queued decoder images. This is a gauge, not cumulative
    /// traffic. It excludes driver padding, host pools and independent references retained by consumers.</summary>
    public long BufferedPlaybackBytes { get; } = Interlocked.Read(ref GpuVideoCounters.BufferedPlaybackBytes);
}

internal static class GpuVideoCounters
{
    internal static long MixerPassthroughFrames, MixerComposedFrames;
    internal static long MixerDirectSubmissions, EncoderSubmissions, MixerOutputReadbacks, MixerCompositionFallbacks;
    internal static long AutomaticCpuFrames, FrameReadbacks, FrameUploads, PlaybackReuploads, GpuCopies;
    internal static long PlaybackReadbackFailures, PreviewReplacements, QueueDrops, BufferedPlaybackBytes;

    internal static bool Readback(bool success)
    {
        if (success) Interlocked.Increment(ref FrameReadbacks);
        return success;
    }

    internal static T Uploaded<T>(T frame) where T : GpuVideoFrame
    {
        Interlocked.Increment(ref FrameUploads);
        return frame;
    }
}
