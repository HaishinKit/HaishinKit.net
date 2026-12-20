using HaishinKit.Streaming;

namespace HaishinKit.Codecs.Linux;

/// <summary>
/// Opt-in Linux GPU encoding. Register "nvenc" (the selected CUDA device) or "vaapi"
/// (see VaapiDevice) on a VideoCodecRegistry. Availability opens a temporary
/// session to check the actual device, requested codec and resolution.
/// </summary>
public sealed class LinuxHardwareVideoEncoderFactory : IVideoEncoderFactory
{
    public string Identifier { get; }

    /// <summary>Try hkvaapi for default H.264 DMA-BUF input before the original libva encoder.
    /// Explicit profile, level, B-frame and codec settings are never dropped.
    /// NVENC always accepts compatible DMA-BUFs regardless of this VA-API preference.</summary>
    public bool PreferDmaBuf { get; init; }

    public LinuxHardwareVideoEncoderFactory(string identifier)
    {
        Identifier = identifier is "vaapi" or "nvenc" ? identifier :
            throw new ArgumentException("Expected vaapi or nvenc.", nameof(identifier));
    }

    public IReadOnlyCollection<VideoStreamCodec> Codecs =>
        [VideoStreamCodec.H264AnnexB, VideoStreamCodec.HevcAnnexB, VideoStreamCodec.Av1];

    // Keep the original direct libva path for applications without libavcodec.
    bool UsesExtendedVaapi(VideoStreamCodec codec, VideoEncoderSettings settings) =>
        Identifier == "vaapi" && (codec != VideoStreamCodec.H264AnnexB ||
            settings.H264Profile != null || settings.H264Level != null || settings.MaxBFrames != 0);

    public bool IsAvailable(VideoStreamCodec codec, VideoEncoderSettings settings)
    {
        if (!OperatingSystem.IsLinux() || !Codecs.Contains(codec)) return false;
        if (UsesExtendedVaapi(codec, settings)) return VaapiVideoEncoder.IsAvailable(codec, settings);
        using var probe = TryPreferredEncoder(codec, settings);
        if (probe != null) return true;
        if (Identifier == "vaapi")
        {
            try { VaapiDevice.ConfigureDirect(); }
            catch (NotSupportedException) { return false; }
        }
        return NativeHardwareVideoEncoder.IsAvailable(Identifier, codec, settings);
    }

    IVideoEncoder? TryPreferredEncoder(VideoStreamCodec codec, VideoEncoderSettings settings)
    {
        if (!PreferDmaBuf || Identifier != "vaapi") return null;
        try { return CreateGpu(codec, settings); }
        catch (NotSupportedException) { return null; }
    }

    /// <summary>Select VA-API or NVENC for DMA-BUF input. Check CanEncode for
    /// the actual DRM layout and driver. NVENC retains packed input on older bridges.</summary>
    public IVideoEncoder CreateGpu(VideoStreamCodec codec, VideoEncoderSettings settings)
    {
        if (Identifier == "nvenc" && Codecs.Contains(codec) && OperatingSystem.IsLinux())
        {
            Mixer.Graphics.DmaBufFrame.RequireBridge();
            return NativeHardwareVideoEncoder.Create(Identifier, codec, settings);
        }
        if (Identifier != "vaapi" || !Codecs.Contains(codec))
            throw new NotSupportedException("DMA-BUF encoding requires VA-API or NVENC.");
        Mixer.Graphics.DmaBufFrame.RequireBridge();
        return VaapiVideoEncoder.Create(codec, settings);
    }

    public IVideoEncoder Create(VideoStreamCodec codec, VideoEncoderSettings settings)
    {
        if (!OperatingSystem.IsLinux() || !Codecs.Contains(codec))
            throw new NotSupportedException($"{Identifier} is unavailable for {codec} on this platform.");
        if (UsesExtendedVaapi(codec, settings)) return VaapiVideoEncoder.Create(codec, settings);
        if (TryPreferredEncoder(codec, settings) is { } preferred) return preferred;
        if (Identifier == "vaapi") VaapiDevice.ConfigureDirect();
        return NativeHardwareVideoEncoder.Create(Identifier, codec, settings);
    }
}
