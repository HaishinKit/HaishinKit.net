using HaishinKit.Streaming;

namespace HaishinKit.Codecs.VulkanVideo;

/// <summary>A driver-reported 4:2:0 Vulkan Video encode profile.</summary>
public sealed record VulkanVideoEncodeProfile(string DeviceName, VideoStreamCodec Codec, uint MinimumWidth,
    uint MinimumHeight, uint MaximumWidth, uint MaximumHeight, ulong MaximumBitrate)
{
    /// <summary>Component depth. A Main10 profile alone does not guarantee HLG signaling.</summary>
    public int BitDepth { get; init; } = 8;
}
