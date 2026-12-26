using HaishinKit.Codecs;

namespace HaishinKit.Mixer.Graphics;

// These decisions recur on every frame. Share immutable diagnostics without retaining any images.
internal static class GpuVideoReadback
{
    internal static readonly GpuVideoDiagnostic SizeMismatch = new(GpuVideoStage.Output,
        GpuVideoFailure.OutputSizeMismatch, "The GPU frame dimensions differ from the output dimensions.");
    internal static readonly GpuVideoDiagnostic TransformRequired = new(GpuVideoStage.Output,
        GpuVideoFailure.OutputTransformRequired, "The queued video transform or HLG conversion needs packed input.");
    internal static readonly GpuVideoDiagnostic PackedInput = new(GpuVideoStage.Output,
        GpuVideoFailure.PackedInputRequired, "The output has no GPU input interface.");
    private static readonly GpuVideoDiagnostic PackedEncoder = new(GpuVideoStage.Output,
        GpuVideoFailure.EncoderRequiresPixels, "The active encoder has no GPU input interface.");
    private static readonly GpuVideoDiagnostic Rejected = new(GpuVideoStage.Output,
        GpuVideoFailure.EncoderRejectedFrame, "The active encoder declined this GPU frame.");
    private static readonly GpuVideoDiagnostic Requested = new(GpuVideoStage.Output,
        GpuVideoFailure.OutputRequestedReadback, "The GPU output requested packed input.");
    internal static readonly GpuVideoDiagnostic ScalingUnavailable = new(GpuVideoStage.Scaling,
        GpuVideoFailure.Unsupported, "GPU downscaling was unavailable. This and smaller renditions require packed input.");

    internal static GpuVideoDiagnostic ScalingFallback(Exception error) =>
        GpuVideoDiagnostic.From(GpuVideoStage.Scaling, error, GpuVideoDevices.SelectedId);

    internal static GpuVideoDiagnostic EncoderFallback(IVideoEncoder encoder)
    {
        while (encoder is IVideoEncoderWrapper wrapper) encoder = wrapper.InnerEncoder;
        return encoder is IGpuVideoEncoder ? Rejected : PackedEncoder;
    }

    // The destination owns its decision. Do not resubmit, even when it skipped the frame.
    internal static GpuVideoDiagnostic? Submit(IGpuVideoOutput output, TimeSpan time, GpuVideoFrame frame)
    {
        if (output.SubmitGpuVideo(time, frame) != GpuVideoSubmission.Readback) return null;
        return (output as MediaMixerOutput)?.LastGpuReadbackDiagnostic ?? Requested;
    }
}
