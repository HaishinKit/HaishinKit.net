#if WINDOWS
using HaishinKit.Interop.MediaFoundation;
using HaishinKit.Streaming;
using HaishinKit.Mixer.Graphics;

namespace HaishinKit.Codecs.MediaFoundation;

/// <summary>Explicit Windows NVENC factory for H.264 and HEVC, or device-bound AV1.</summary>
/// <remarks>AV1, B-frames and explicit adapter selection require the hkvideo_hw bridge.
/// Otherwise packed H.264 and HEVC can also use the NVIDIA Media Foundation transform.</remarks>
public sealed class MediaFoundationNvencEncoderFactory : IVideoEncoderFactory
{
    readonly DxgiVideoDevice? device;

    public MediaFoundationNvencEncoderFactory() { }

    /// <summary>Bind AV1 only, leaving automatic H.264 and HEVC selection unchanged.</summary>
    public MediaFoundationNvencEncoderFactory(DxgiVideoDevice device) : this(device, false) { }

    /// <summary>Bind AV1 and optionally H.264 and HEVC to a borrowed D3D11 device.
    /// If the adapter cannot import textures, try packed NV12 on the selected encoder.</summary>
    public MediaFoundationNvencEncoderFactory(DxgiVideoDevice device, bool includeH264AndHevc)
    {
        this.device = device ?? throw new ArgumentNullException(nameof(device));
        this.includeH264AndHevc = includeH264AndHevc;
    }

    readonly bool includeH264AndHevc;

    public string Identifier => "media-foundation-nvenc";
    // Existing factory registrations must leave automatic AV1 selection alone.
    internal bool IncludeAv1 { get; init; }
    public IReadOnlyCollection<VideoStreamCodec> Codecs => device != null && !includeH264AndHevc
        ? [VideoStreamCodec.Av1] : device != null || IncludeAv1
        ? [VideoStreamCodec.H264AnnexB, VideoStreamCodec.HevcAnnexB, VideoStreamCodec.Av1]
        : [VideoStreamCodec.H264AnnexB, VideoStreamCodec.HevcAnnexB];
    private bool Supports(VideoStreamCodec codec, VideoEncoderSettings settings) =>
        OperatingSystem.IsWindows() && Codecs.Contains(codec) &&
        CodecCapabilities.GetVideoEncoderOptions(codec, "nvenc")?.SupportsOverrides(settings) == true;

    public bool IsAvailable(VideoStreamCodec codec, VideoEncoderSettings settings)
    {
        if (!Supports(codec, settings)) return false;
        if (settings.MaxBFrames == 0 && GpuVideoDevices.SelectedId == null) return true;
        using var direct = device == null ? null : NativeHardwareVideoEncoder.TryCreateDxgi(device, settings, codec, hlg: false);
        return direct != null || NativeHardwareVideoEncoder.IsAvailable("nvenc", codec, settings);
    }

    public IVideoEncoder Create(VideoStreamCodec codec, VideoEncoderSettings settings)
    {
        if (!Supports(codec, settings)) throw new NotSupportedException("Unsupported codec or settings for this Windows NVENC factory.");
        var selection = GpuVideoDevices.Bind();
        if (device != null && NativeHardwareVideoEncoder.TryCreateDxgi(device, settings, codec, hlg: false) is { } native)
            return native;
        // The legacy transform cannot preserve a selected adapter or reordered timestamps.
        if (codec == VideoStreamCodec.Av1 || settings.MaxBFrames > 0 || selection != null)
            return NativeHardwareVideoEncoder.Create("nvenc", codec, settings);
        if (device != null)
        {
            try { return NativeHardwareVideoEncoder.Create("nvenc", codec, settings); }
            catch (NotSupportedException) { /* Default device, legacy NVIDIA transform below. */ }
        }
        return new Nvidia(codec, settings);
    }
    sealed class Nvidia : IVideoEncoder, IBufferedVideoEncoder
    {
        readonly MediaFoundationRuntime runtime = new();
        IVideoEncoder? encoder;
        IVideoEncoder Active => encoder ?? throw new ObjectDisposedException(nameof(Nvidia));

        public Nvidia(VideoStreamCodec codec, VideoEncoderSettings settings)
        {
            try
            {
                encoder = MediaFoundationDxgiVideoCodec.CreateNvenc(codec == VideoStreamCodec.HevcAnnexB, settings);
            }
            catch { runtime.Dispose(); throw; }
        }

        public byte[]? ReadSequenceHeader() => Active.ReadSequenceHeader();
        public IReadOnlyList<EncodedSample> Encode(ReadOnlySpan<byte> nv12, long time, long duration)
            => Active.Encode(nv12, time, duration);
        public void EncodeInto(ReadOnlySpan<byte> frame, long time, long duration, ref EncodedPacketWriter writer) =>
            ((MediaFoundationDxgiVideoCodec)Active).EncodeInto(frame, time, duration, ref writer);
        public IReadOnlyList<EncodedSample> Drain() => Active.Drain();
        public int SetTargetBitrate(int bitrate) => Active.SetTargetBitrate(bitrate);
        public void RequestKeyFrame() => Active.RequestKeyFrame();
        public void Dispose()
        {
            var active = encoder;
            if (active is null) return;
            encoder = null;
            using (runtime) active.Dispose();
        }
    }

}
#endif
