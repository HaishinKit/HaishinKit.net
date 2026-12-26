#if WINDOWS
using HaishinKit.Interop.MediaFoundation;
using HaishinKit.Mixer.Graphics;
using System.Runtime.InteropServices;
using HaishinKit.Streaming;

namespace HaishinKit.Codecs.MediaFoundation;

internal sealed class MediaFoundationVideoEncoderFactory : IVideoEncoderFactory
{
    public string Identifier => "media-foundation";
    public IReadOnlyCollection<VideoStreamCodec> Codecs => [VideoStreamCodec.H264AnnexB, VideoStreamCodec.HevcAnnexB];
    public bool IsAvailable(VideoStreamCodec codec, VideoEncoderSettings settings) => codec is VideoStreamCodec.H264AnnexB or VideoStreamCodec.HevcAnnexB;

    public IVideoEncoder Create(VideoStreamCodec codec, VideoEncoderSettings settings) =>
        new Encoder(codec == VideoStreamCodec.HevcAnnexB, settings);

    internal sealed class Encoder : IVideoEncoder, IBufferedVideoEncoder, IGpuVideoEncoder, IBufferedGpuVideoEncoder, IVideoEncoderWrapper
    {
        private readonly MediaFoundationRuntime runtime;
        private readonly DxgiVideoDevice? ownedDevice;
        private IVideoEncoder? inner;

        public Encoder(bool hevc, VideoEncoderSettings settings, bool hlg = false,
            DxgiVideoDevice? device = null, bool allowSoftwareFallback = false, bool requireHardwareMft = false)
        {
            if (!hevc && settings.H264Profile is not (null or 66 or 77 or 100))
                throw new NotSupportedException("Media Foundation supports H.264 Baseline, Main and High profiles.");
            runtime = new();
            try
            {
                if (requireHardwareMft)
                    device ??= ownedDevice = new DxgiVideoDevice();
                if (device != null)
                {
                    // Some MFTs reject BPictureCount or emit an unspecified transfer
                    // function for Main10. Keep the texture on its original adapter.
                    if (!requireHardwareMft && (hlg || settings.MaxBFrames > 0) &&
                        NativeHardwareVideoEncoder.TryCreateDxgi(device, settings,
                            hevc ? VideoStreamCodec.HevcAnnexB : VideoStreamCodec.H264AnnexB, hlg) is { } native)
                    {
                        inner = native;
                        return;
                    }
                    try
                    {
                        if (hlg) Mf.ProbeP010Input(device, settings.Width, settings.Height);
                        inner = hlg ? MediaFoundationDxgiVideoCodec.CreateHlg(settings, device) :
                            new MediaFoundationDxgiVideoCodec(device, hevc, settings);
                        return;
                    }
                    catch (Exception error) when (!requireHardwareMft && allowSoftwareFallback &&
                        error is NotSupportedException or NotImplementedException or COMException or ArgumentException
                            or InvalidCastException or UnauthorizedAccessException or EntryPointNotFoundException)
                    {
                        // No input was submitted. Select the normal byte-input transform for this session.
                    }
                }
                if (hlg)
                {
                    // Host probes must also verify a real Main10 stream, including VUI.
                    try
                    {
                        inner = NativeHardwareVideoEncoder.CreateNvencHlg(VideoStreamCodec.HevcAnnexB, settings);
                        return;
                    }
                    catch (NotSupportedException) { /* Try the system HEVC encoder. */ }
                }
                inner = hlg ? MediaFoundationDxgiVideoCodec.CreateHlg(settings) :
                    new MediaFoundationVideoCodec(hevc, settings);
            }
            catch
            {
                ownedDevice?.Dispose();
                runtime.Dispose();
                throw;
            }
        }

        private IVideoEncoder Active => inner ?? throw new ObjectDisposedException(nameof(Encoder));
        IVideoEncoder IVideoEncoderWrapper.InnerEncoder => Active;

        public bool CanEncode(GpuVideoFrame frame) => inner is IGpuVideoEncoder gpu && gpu.CanEncode(frame);
        public IReadOnlyList<EncodedSample> EncodeGpu(GpuVideoFrame frame, long time, long duration) =>
            Active is IGpuVideoEncoder gpu ? gpu.EncodeGpu(frame, time, duration) :
                throw new NotSupportedException("The active Media Foundation encoder requires host input.");

        public void EncodeGpuInto(GpuVideoFrame frame, long time, long duration, ref EncodedPacketWriter writer)
        {
            if (Active is IBufferedGpuVideoEncoder buffered)
            {
                buffered.EncodeGpuInto(frame, time, duration, ref writer);
                return;
            }
            if (Active is not MediaFoundationDxgiVideoCodec hardware || frame is not DxgiVideoFrame texture)
                throw new NotSupportedException("Expected a DXGI encoder and matching texture.");
            hardware.EncodeInto(texture, time, duration, ref writer);
        }

        public byte[]? ReadSequenceHeader() => Active.ReadSequenceHeader();
        public IReadOnlyList<EncodedSample> Encode(ReadOnlySpan<byte> nv12, long time, long duration) =>
            Active.Encode(nv12, time, duration);
        public void EncodeInto(ReadOnlySpan<byte> frame, long time, long duration, ref EncodedPacketWriter writer)
        {
            var active = Active;
            if (active is MediaFoundationDxgiVideoCodec hardware)
                hardware.EncodeInto(frame, time, duration, ref writer);
            else if (active is IBufferedVideoEncoder buffered)
                buffered.EncodeInto(frame, time, duration, ref writer);
            else
                ((MediaFoundationVideoCodec)active).EncodeInto(frame, time, duration, ref writer);
        }
        public IReadOnlyList<EncodedSample> Drain() => Active.Drain();
        public int SetTargetBitrate(int bitrate) => Active.SetTargetBitrate(bitrate);
        public void RequestKeyFrame() => Active.RequestKeyFrame();

        public void Dispose()
        {
            var active = inner;
            if (active is null)
                return;
            inner = null;
            using (runtime)
            using (ownedDevice)
                active.Dispose();
        }
    }
}

// Unlike the automatic DXGI factory, this route always uses a hardware MFT, even
// with B-frames. Packed NV12 is uploaded to the selected adapter by the codec.
internal sealed class MediaFoundationHardwareEncoderFactory(DxgiVideoDevice? device = null) : IVideoEncoderFactory
{
    internal const string FactoryIdentifier = "media-foundation-hardware";
    public string Identifier => FactoryIdentifier;
    public IReadOnlyCollection<VideoStreamCodec> Codecs => [VideoStreamCodec.H264AnnexB, VideoStreamCodec.HevcAnnexB];

    public bool IsAvailable(VideoStreamCodec codec, VideoEncoderSettings settings) =>
        CodecCapabilities.GetVideoEncoderOptions(codec, "media-foundation")?.SupportsOverrides(settings) == true;

    public IVideoEncoder Create(VideoStreamCodec codec, VideoEncoderSettings settings) =>
        IsAvailable(codec, settings)
            ? new MediaFoundationVideoEncoderFactory.Encoder(codec == VideoStreamCodec.HevcAnnexB, settings,
                device: device, requireHardwareMft: true)
            : throw new NotSupportedException("Unsupported Media Foundation hardware encoder codec or settings.");
}

/// <summary>Register on a dedicated output registry to use the compositor's D3D11 device.
/// Keep the device alive through drain and disposal. Automatic fallback applies only at creation.</summary>
public sealed class MediaFoundationDxgiEncoderFactory : IVideoEncoderFactory
{
    private readonly DxgiVideoDevice device;
    private readonly bool allowSoftwareFallback;

    public MediaFoundationDxgiEncoderFactory(DxgiVideoDevice device, bool allowSoftwareFallback = false)
    {
        this.device = device ?? throw new ArgumentNullException(nameof(device));
        this.allowSoftwareFallback = allowSoftwareFallback;
    }

    /// <summary>Select this registered factory explicitly for reordered SDR output.</summary>
    public const string FactoryIdentifier = "media-foundation-dxgi";
    public string Identifier => FactoryIdentifier;
    public IReadOnlyCollection<VideoStreamCodec> Codecs => [VideoStreamCodec.H264AnnexB, VideoStreamCodec.HevcAnnexB];

    public bool IsAvailable(VideoStreamCodec codec, VideoEncoderSettings settings) =>
        OperatingSystem.IsWindows() && device.DevicePointer != 0 &&
        codec is VideoStreamCodec.H264AnnexB or VideoStreamCodec.HevcAnnexB &&
        CodecCapabilities.GetVideoEncoderOptions(codec)?.SupportsOverrides(settings) == true;

    public IVideoEncoder Create(VideoStreamCodec codec, VideoEncoderSettings settings) =>
        IsAvailable(codec, settings)
            ? new MediaFoundationVideoEncoderFactory.Encoder(codec == VideoStreamCodec.HevcAnnexB, settings,
                device: device, allowSoftwareFallback: allowSoftwareFallback)
            : throw new NotSupportedException("The DXGI encoder requires supported SDR AVC or HEVC settings.");
}
#endif
