using HaishinKit.Streaming;
using HaishinKit.Mixer.Graphics;

namespace HaishinKit.Codecs;

internal interface IBufferedGpuVideoEncoder
{
    void EncodeGpuInto(GpuVideoFrame frame, long time, long duration, ref EncodedPacketWriter writer);
}

// Some GPU-capable wrappers also support a packed-only backend. Inspect the selected
// encoder after a rejection without repeating CanEncode, which can import an image.
internal interface IVideoEncoderWrapper
{
    IVideoEncoder InnerEncoder { get; }
}

/// <summary>A video encoding or decoding session that owns its selected backend.</summary>
/// <remarks>
/// Create, use and dispose the session on one processing thread.
/// The Windows Media Foundation backend requires an MTA thread.
/// </remarks>
public sealed class VideoCodec : IVideoDecoder, IVideoEncoder, IGpuVideoEncoder, IVideoEncoderWrapper
{
    private IVideoDecoder? decoder;
    private IVideoEncoder? encoder;
    IVideoEncoder IVideoEncoderWrapper.InnerEncoder => Encoder;
    internal IBufferedGpuVideoEncoder? BufferedGpuEncoder => Encoder as IBufferedGpuVideoEncoder;
    public bool CanEncode(GpuVideoFrame frame) => Encoder is IGpuVideoEncoder gpu && gpu.CanEncode(frame);
    public IReadOnlyList<EncodedSample> EncodeGpu(GpuVideoFrame frame, long time, long duration)
    {
        var active = Encoder;
        if (active is IGpuVideoEncoder gpu && gpu.CanEncode(frame))
            return gpu.EncodeGpu(frame, time, duration);
        // CanEncode is also false once the native encoder has ended input.
        while (active is IVideoEncoderWrapper wrapper) active = wrapper.InnerEncoder;
        if (active is INativeHardwareEncoder native and IGpuVideoEncoder) native.Check();
        throw new NotSupportedException("The selected encoder cannot accept this GPU frame.");
    }

    internal IBufferedVideoEncoder? BufferedEncoder => Encoder as IBufferedVideoEncoder;
    private bool disposed;

    private VideoCodec(IVideoDecoder decoder) => this.decoder = decoder;

    internal VideoCodec(IVideoEncoder encoder) => this.encoder = encoder;

    /// <summary>Creates a video encoder using the supplied or shared registry.</summary>
    public static IVideoEncoder CreateEncoder(VideoStreamCodec codec, VideoEncoderSettings settings,
        VideoCodecRegistry? registry = null, string? factoryIdentifier = null) =>
        new VideoCodec((registry ?? VideoCodecRegistry.Shared).CreateEncoder(codec, settings, factoryIdentifier));

    /// <inheritdoc/>
    public byte[]? ReadSequenceHeader() => Encoder.ReadSequenceHeader();

    /// <inheritdoc/>
    public IReadOnlyList<EncodedSample> Encode(ReadOnlySpan<byte> nv12, long time, long duration) =>
        Encoder.Encode(nv12, time, duration);

    IReadOnlyList<EncodedSample> IVideoEncoder.Drain() => Encoder.Drain();

    /// <inheritdoc/>
    public int SetTargetBitrate(int bitrate) => Encoder.SetTargetBitrate(bitrate);

    /// <inheritdoc/>
    public void RequestKeyFrame() => Encoder.RequestKeyFrame();

    internal int? EncoderTargetBitrate => (Encoder as IEncoderTargetBitrate)?.TargetBitrate;

    /// <summary>Requests native output on the decoding thread. Retain before leaving the callback.
    /// Initialization or format failures are reported to the caller. Use CreateDecoder for host output.</summary>
    /// <remarks>On Windows retained textures keep their readback resources alive.
    /// To share the encoder device, use the overload accepting a DxgiVideoDevice.</remarks>
    public static VideoCodec CreateGpuDecoder(VideoStreamCodec codec, GpuVideoDecoderOutput output, bool hlg = false)
    {
        ArgumentNullException.ThrowIfNull(output);
#if WINDOWS
        if (OperatingSystem.IsWindows())
        {
            var device = new DxgiVideoDevice();
            try
            {
                var decoder = CreateGpuDecoder(device, codec, output, hlg);
                decoder.ownedDevice = device;
                return decoder;
            }
            catch { device.Dispose(); throw; }
        }
#else
        if (OperatingSystem.IsMacOS()) return new(VideoToolbox.VideoToolboxDecoderFactory.CreateGpu(codec, output, hlg));
        if (OperatingSystem.IsLinux()) return new(new Linux.VaapiVideoDecoderFactory(hlg).CreateGpu(codec, output));
#endif
        throw new PlatformNotSupportedException("Unsupported GPU decoder or color format.");
    }

#if WINDOWS
    private DxgiVideoDevice? ownedDevice;

    public static VideoCodec CreateGpuDecoder(DxgiVideoDevice device, VideoStreamCodec codec, GpuVideoDecoderOutput output) =>
        CreateGpuDecoder(device, codec, output, hlg: false);

    /// <summary>Decodes to NV12 or, for HEVC or AV1 Main10 HLG, P010 on the supplied D3D11 device.</summary>
    public static VideoCodec CreateGpuDecoder(DxgiVideoDevice device, VideoStreamCodec codec,
        GpuVideoDecoderOutput output, bool hlg)
    {
        if (!hlg) return new(new MediaFoundation.MediaFoundationDxgiDecoder(device, codec, output));
        if (codec is not (VideoStreamCodec.HevcAnnexB or VideoStreamCodec.Av1))
            throw new NotSupportedException("DXGI HLG decoding requires HEVC or AV1 Main10.");
        ArgumentNullException.ThrowIfNull(device);
        return new(new MediaFoundation.HlgP010Decoder(device, output, null,
            requiredMediaFoundationCodec: codec == VideoStreamCodec.Av1 ? codec : null));
    }
#endif

    /// <summary>Creates a video decoder that delivers frames through a synchronous callback.</summary>
    public static VideoCodec CreateDecoder(VideoStreamCodec codec, VideoDecoderOutput output,
        VideoCodecRegistry? registry = null, string? factoryIdentifier = null) =>
        new((registry ?? VideoCodecRegistry.Shared).CreateDecoder(codec, output, factoryIdentifier));

    private IVideoDecoder Decoder => disposed ? throw new ObjectDisposedException(nameof(VideoCodec))
        : decoder ?? throw new InvalidOperationException("This video session is an encoder.");

    private IVideoEncoder Encoder => disposed ? throw new ObjectDisposedException(nameof(VideoCodec))
        : encoder ?? throw new InvalidOperationException("This video session is a decoder.");

    /// <inheritdoc/>
    public void Push(ReadOnlySpan<byte> data, TimeSpan presentationTime, TimeSpan? decodeTime = null) =>
        Decoder.Push(data, presentationTime, decodeTime);

    /// <inheritdoc/>
    public void Reset() => Decoder.Reset();

    /// <inheritdoc/>
    public void Drain() => Decoder.Drain();

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        var active = (IDisposable?)decoder ?? encoder;
        decoder = null;
        encoder = null;
#if WINDOWS
        using (ownedDevice)
#endif
            active?.Dispose();
    }
}
