using HaishinKit.Mixer.Graphics;
using HaishinKit.Streaming;

namespace HaishinKit.Codecs;

/// <summary>A hardware candidate rejected during automatic codec startup.</summary>
/// <param name="Backend">The requested hardware selector.</param>
/// <param name="Reason">Portable classification of the failure.</param>
/// <param name="Error">Original error, or a description of a missing first picture.</param>
public sealed record VideoCodecFailure(string Backend, GpuVideoFailure Reason, Exception Error);

/// <summary>An immutable snapshot of one automatic encoder or decoder decision.</summary>
/// <remarks>Only eligible hardware candidates that were actually tried can fail. The standard
/// route may itself use hardware. Selection does not establish the storage of individual frames.</remarks>
public sealed class VideoCodecSelection
{
    /// <summary>The requested bitstream format.</summary>
    public VideoStreamCodec Codec { get; }
    /// <summary>True for Main10 HLG, false for SDR.</summary>
    public bool Hlg { get; }
    /// <summary>Selected automatic hardware backend, or null for the standard route.</summary>
    public string? Backend { get; }
    /// <summary>Rejected hardware candidates in attempt order, before this selection.</summary>
    public IReadOnlyList<VideoCodecFailure> Failures { get; }

    internal VideoCodecSelection(VideoStreamCodec codec, bool hlg, string? backend = null,
        IReadOnlyList<VideoCodecFailure>? failures = null) =>
        (Codec, Hlg, Backend, Failures) = (codec, hlg, backend, failures ?? []);

    internal VideoCodecSelection Select(string backend) => new(Codec, Hlg, backend, Failures);

    internal VideoCodecSelection Reject(string backend, Exception error) =>
        new(Codec, Hlg, failures: Array.AsReadOnly<VideoCodecFailure>(
            [.. Failures, new(backend, GpuVideoDiagnostic.Classify(error), error)]));

    internal void Report(IProgress<VideoCodecSelection>? progress)
    {
        // Observers are outside the retry boundary. A logging failure must never replay a picture.
        try { progress?.Report(this); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            // Even a trace listener can be the failing observer. Do not call back into application
            // logging here and strand a newly opened decoder before its owner can dispose it.
        }
    }
}
