using System.Buffers;
using HaishinKit.Mixer.Graphics;
using HaishinKit.Streaming;

namespace HaishinKit.Codecs.VideoToolbox;

/// <summary>Decodes macOS AV1 with VideoToolbox and falls back to libaom during startup.</summary>
/// <remarks>Input is a low-overhead OBU stream with an in-band sequence header.
/// Standalone sized sequence headers, temporal delimiters, metadata and padding
/// (up to 65,535 bytes in total) wait for the next picture and use its timestamps.
/// Hardware selection is deferred until the first picture after creation or reset.</remarks>
public sealed class VideoToolboxAv1Decoder : IVideoDecoder
{
    private static readonly Lazy<Exception?> HardwareProbe = new(VideoToolboxDecoderFactory.ProbeAv1);
    internal static Exception? HardwareFailure => HardwareProbe.Value;
    private readonly VideoDecoderOutput? output;
    private readonly GpuVideoDecoderOutput? gpuOutput;
    private readonly bool hlg, requireHardware;
    private IVideoDecoder? decoder;
    private Av1HardwareFormat? format;
    private ArrayBufferWriter<byte>? prefix;
    private bool drained, disposed;
    internal IProgress<VideoCodecSelection>? SelectionProgress { get; init; }

    /// <summary>Platform and bridge capability. Actual hardware allocation depends on the stream and load.</summary>
    public static bool IsHardwareSupported => HardwareFailure == null;

    /// <summary>True while a hardware-only VideoToolbox session is active.</summary>
    public bool UsingHardware => format != null;

    public VideoToolboxAv1Decoder(VideoDecoderOutput output, bool hlg = false, bool requireHardware = false)
        : this(output ?? throw new ArgumentNullException(nameof(output)), hlg, requireHardware, null) { }

    internal VideoToolboxAv1Decoder(VideoDecoderOutput? output, bool hlg, bool requireHardware, GpuVideoDecoderOutput? gpuOutput)
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();
        if (requireHardware && HardwareFailure is { } failure)
            throw new NotSupportedException("Hardware AV1 decoding is unavailable.", failure);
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
        // A delimiter by itself would become an empty VideoToolbox sample.
        // Keep split configuration and metadata together for software fallback too.
        if (Av1Obu.IsAuxiliary(data))
        {
            Av1Obu.Append(ref prefix, data);
            return;
        }
        if (prefix != null)
        {
            data = (byte[])[.. prefix.WrittenSpan, .. data];
            prefix = null;
        }
        if (decoder != null && !UsingHardware)
        {
            decoder.Push(data, presentationTime, decodeTime);
            return;
        }

        Exception? failure = HardwareFailure;
        if (failure == null)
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
            void Commit()
            {
                if (delivered) return;
                delivered = true;
                if (SelectionProgress != null)
                    new VideoCodecSelection(VideoStreamCodec.Av1, hlg, "video-toolbox").Report(SelectionProgress);
            }
            try
            {
                var next = Av1HardwareFormat.Parse(sequence, hlg);
                // Keep the original host callback so the decoder can rent playback pictures.
                decoder = VideoToolboxDecoderFactory.CreateAv1(next, hlg, output, gpuOutput, Commit);
                format = next;
                decoder.Push(data[offset..], presentationTime, decodeTime);
                if (!delivered) throw new InvalidDataException("VideoToolbox did not produce an AV1 keyframe.");
                return;
            }
            catch (Exception e) when (!delivered && !requireHardware && e is
                InvalidOperationException or InvalidDataException or NotSupportedException or EntryPointNotFoundException)
            {
                failure = e;
                Release();
            }
        }
        if (output == null || requireHardware) throw new NotSupportedException("Hardware AV1 decoding is unavailable.");
        if (SelectionProgress != null)
            new VideoCodecSelection(VideoStreamCodec.Av1, hlg).Reject("video-toolbox", failure).Report(SelectionProgress);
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
        prefix = null;
        decoder?.Drain();
    }

    private void Release()
    {
        prefix = null;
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
