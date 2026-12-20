using HaishinKit.Mixer.Graphics;
using HaishinKit.Streaming;

namespace HaishinKit.Codecs.VideoToolbox;

/// <summary>Decodes macOS AV1 with VideoToolbox and falls back to libaom during startup.</summary>
/// <remarks>Input is a low-overhead OBU stream with an in-band sequence header.
/// Hardware selection is deferred until the first access unit after creation or reset.</remarks>
public sealed class VideoToolboxAv1Decoder : IVideoDecoder
{
    private static readonly Lazy<bool> Supported = new(VideoToolboxDecoderFactory.SupportsAv1);
    private readonly VideoDecoderOutput? output;
    private readonly GpuVideoDecoderOutput? gpuOutput;
    private readonly bool hlg, requireHardware;
    private IVideoDecoder? decoder;
    private Av1HardwareFormat? format;
    private bool drained, disposed;

    /// <summary>Platform and bridge capability. Actual hardware allocation depends on the stream and load.</summary>
    public static bool IsHardwareSupported => Supported.Value;

    /// <summary>True while a hardware-only VideoToolbox session is active.</summary>
    public bool UsingHardware => format != null;

    public VideoToolboxAv1Decoder(VideoDecoderOutput output, bool hlg = false, bool requireHardware = false)
        : this(output ?? throw new ArgumentNullException(nameof(output)), hlg, requireHardware, null) { }

    internal VideoToolboxAv1Decoder(VideoDecoderOutput? output, bool hlg, bool requireHardware, GpuVideoDecoderOutput? gpuOutput)
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();
        if (requireHardware && !IsHardwareSupported) throw new NotSupportedException("Hardware AV1 decoding is unavailable.");
        this.output = output;
        this.gpuOutput = gpuOutput;
        this.hlg = hlg;
        this.requireHardware = requireHardware;
    }

    public void Push(ReadOnlySpan<byte> data, TimeSpan presentationTime, TimeSpan? decodeTime = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (drained) throw new InvalidOperationException("Reset the drained decoder before providing input.");
        if (data.IsEmpty) throw new ArgumentException("Expected an AV1 access unit.", nameof(data));
        if (decoder != null && !UsingHardware)
        {
            decoder.Push(data, presentationTime, decodeTime);
            return;
        }

        if (IsHardwareSupported)
        {
            var sequence = Av1HardwareFormat.Sequence(data, out int offset);
            if (format != null && (sequence.IsEmpty || sequence.SequenceEqual(format.Config.AsSpan(4))))
            {
                // Never switch backends on a dependent frame without reference pictures.
                decoder!.Push(data[offset..], presentationTime, decodeTime);
                return;
            }
            Release();
            bool delivered = false;
            try
            {
                var next = Av1HardwareFormat.Parse(sequence, hlg);
                decoder = VideoToolboxDecoderFactory.CreateAv1(next, hlg, output == null ? null : (frame, pts, duration) =>
                {
                    delivered = true;
                    output(frame, pts, duration);
                }, gpuOutput == null ? null : (frame, pts, duration) =>
                {
                    delivered = true;
                    gpuOutput(frame, pts, duration);
                });
                format = next;
                decoder.Push(data[offset..], presentationTime, decodeTime);
                if (!delivered) throw new InvalidDataException("VideoToolbox did not produce an AV1 keyframe.");
                return;
            }
            catch (Exception e) when (!delivered && !requireHardware && e is
                InvalidOperationException or InvalidDataException or NotSupportedException or EntryPointNotFoundException)
            {
                Release();
            }
        }
        if (output == null || requireHardware) throw new NotSupportedException("Hardware AV1 decoding is unavailable.");
        var software = SoftwareVideoCodecs.Decoder(VideoStreamCodec.Av1, hlg);
        if (software?.IsAvailable(VideoStreamCodec.Av1) != true) throw new NotSupportedException("AV1 software decoding requires libaom.");
        decoder = software.Create(VideoStreamCodec.Av1, output);
        decoder.Push(data, presentationTime, decodeTime);
    }

    public void Drain()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (drained) return;
        drained = true;
        decoder?.Drain();
    }

    private void Release()
    {
        decoder?.Dispose();
        decoder = null;
        format = null;
    }

    public void Reset()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        Release();
        drained = false;
    }

    public void Dispose()
    {
        disposed = true;
        Release();
    }
}
