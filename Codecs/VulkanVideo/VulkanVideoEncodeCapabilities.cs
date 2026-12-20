using System.IO;
using HaishinKit.Mixer.Graphics;
using System.Runtime.InteropServices;
using HaishinKit.Streaming;
using Silk.NET.Vulkan;
using Silk.NET.Vulkan.Video;

namespace HaishinKit.Codecs.VulkanVideo;

/// <summary>Queries Vulkan Video profiles without starting an encoder or launching an external process.</summary>
public static unsafe class VulkanVideoEncodeCapabilities
{
    private const StdVideoH264ProfileIdc H264HighProfile = (StdVideoH264ProfileIdc)100;
    private const StdVideoH265ProfileIdc H265MainProfile = (StdVideoH265ProfileIdc)1;

    /// <summary>Returns the original SDR profiles. Pass includeMain10 to query HEVC 10-bit support too.</summary>
    public static IReadOnlyList<VulkanVideoEncodeProfile> Query() => Query(includeMain10: false);

    public static IReadOnlyList<VulkanVideoEncodeProfile> Query(bool includeMain10)
    {
        var selection = GpuVideoDevices.Bind();
        using var vk = TryGetApi();
        if (vk is null)
            return [];
        var app = new ApplicationInfo { SType = StructureType.ApplicationInfo, ApiVersion = Vk.Version13 };
        var create = new InstanceCreateInfo { SType = StructureType.InstanceCreateInfo, PApplicationInfo = &app };
        if (vk.CreateInstance(in create, null, out Instance instance) != Result.Success)
            return [];

        try
        {
            var getCapabilities = (delegate* unmanaged<PhysicalDevice, VideoProfileInfoKHR*, VideoCapabilitiesKHR*, Result>)
                vk.GetInstanceProcAddr(instance, "vkGetPhysicalDeviceVideoCapabilitiesKHR").Handle;
            if (getCapabilities == null)
                return [];

            uint count = 0;
            if (vk.EnumeratePhysicalDevices(instance, &count, null) != Result.Success || count == 0)
                return [];

            var result = new List<VulkanVideoEncodeProfile>();
            var devices = new PhysicalDevice[count];
            fixed (PhysicalDevice* first = devices)
            {
                if (vk.EnumeratePhysicalDevices(instance, &count, first) != Result.Success)
                    return [];
            }

            for (int i = 0; i < count; i++)
            {
                PhysicalDevice device = devices[i];
                vk.GetPhysicalDeviceProperties(device, out PhysicalDeviceProperties properties);
                if (properties.ApiVersion < Vk.Version13 ||
                    (selection != null && !VulkanVideoCompositor.MatchesSelection(vk, device, selection)))
                    continue;
                var v13 = new PhysicalDeviceVulkan13Features { SType = StructureType.PhysicalDeviceVulkan13Features };
                var v12 = new PhysicalDeviceVulkan12Features { SType = StructureType.PhysicalDeviceVulkan12Features, PNext = &v13 };
                var features = new PhysicalDeviceFeatures2 { SType = StructureType.PhysicalDeviceFeatures2, PNext = &v12 };
                vk.GetPhysicalDeviceFeatures2(device, &features);
                if (!v13.Synchronization2 || !v12.TimelineSemaphore)
                    continue;
                var extensions = GetDeviceExtensions(vk, device);
                if (!extensions.Contains("VK_KHR_push_descriptor") || !extensions.Contains("VK_KHR_video_queue") ||
                    !extensions.Contains("VK_KHR_video_encode_queue"))
                    continue;
                var operations = GetQueueOperations(vk, device);
                if (operations == 0)
                    continue;
                string name = Marshal.PtrToStringUTF8((nint)properties.DeviceName) ?? "";
                var h264 = new VideoEncodeH264ProfileInfoKHR
                {
                    SType = StructureType.VideoEncodeH264ProfileInfoKhr,
                    StdProfileIdc = H264HighProfile
                };
                var h265 = new VideoEncodeH265ProfileInfoKHR
                {
                    SType = StructureType.VideoEncodeH265ProfileInfoKhr,
                    StdProfileIdc = H265MainProfile
                };
                var h264Caps = new VideoEncodeH264CapabilitiesKHR { SType = StructureType.VideoEncodeH264CapabilitiesKhr };
                var h265Caps = new VideoEncodeH265CapabilitiesKHR { SType = StructureType.VideoEncodeH265CapabilitiesKhr };
                AddProfile(VideoCodecOperationFlagsKHR.EncodeH264BitKhr, VideoStreamCodec.H264AnnexB, &h264, &h264Caps);
                AddProfile(VideoCodecOperationFlagsKHR.EncodeH265BitKhr, VideoStreamCodec.HevcAnnexB, &h265, &h265Caps);

                if (includeMain10)
                {
                    h265.StdProfileIdc = (StdVideoH265ProfileIdc)2; // Main 10
                    h265Caps = new() { SType = StructureType.VideoEncodeH265CapabilitiesKhr };
                    AddProfile(VideoCodecOperationFlagsKHR.EncodeH265BitKhr, VideoStreamCodec.HevcAnnexB, &h265, &h265Caps, 10);
                }

                void AddProfile(VideoCodecOperationFlagsKHR operation, VideoStreamCodec codec, void* codecProfile,
                    void* codecCapabilities, int bitDepth = 8)
                {
                    string extension = codec == VideoStreamCodec.H264AnnexB ? "VK_KHR_video_encode_h264" : "VK_KHR_video_encode_h265";
                    if ((operations & operation) == 0 || !extensions.Contains(extension))
                        return;
                    var profile = new VideoProfileInfoKHR
                    {
                        SType = StructureType.VideoProfileInfoKhr,
                        PNext = codecProfile,
                        VideoCodecOperation = operation,
                        ChromaSubsampling = VideoChromaSubsamplingFlagsKHR.Subsampling420BitKhr,
                        LumaBitDepth = bitDepth == 10 ? VideoComponentBitDepthFlagsKHR.Depth10BitKhr : VideoComponentBitDepthFlagsKHR.Depth8BitKhr,
                        ChromaBitDepth = bitDepth == 10 ? VideoComponentBitDepthFlagsKHR.Depth10BitKhr : VideoComponentBitDepthFlagsKHR.Depth8BitKhr
                    };
                    var encode = new VideoEncodeCapabilitiesKHR
                    {
                        SType = StructureType.VideoEncodeCapabilitiesKhr,
                        PNext = codecCapabilities
                    };
                    var caps = new VideoCapabilitiesKHR { SType = StructureType.VideoCapabilitiesKhr, PNext = &encode };
                    if (getCapabilities(device, &profile, &caps) == Result.Success &&
                        (encode.RateControlModes & VideoEncodeRateControlModeFlagsKHR.CbrBitKhr) != 0)
                        result.Add(new VulkanVideoEncodeProfile(name, codec, caps.MinCodedExtent.Width, caps.MinCodedExtent.Height,
                            caps.MaxCodedExtent.Width, caps.MaxCodedExtent.Height, encode.MaxBitrate) { BitDepth = bitDepth });
                }
            }
            return result;
        }
        finally
        {
            vk.DestroyInstance(instance, null);
        }
    }

    private static Vk? TryGetApi()
    {
        try { return Vk.GetApi(); }
        catch (Exception error) when (error is FileNotFoundException or DllNotFoundException or BadImageFormatException)
        {
            return null;
        }
    }

    private static HashSet<string> GetDeviceExtensions(Vk vk, PhysicalDevice device)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        uint count = 0;
        if (vk.EnumerateDeviceExtensionProperties(device, (byte*)null, &count, null) != Result.Success)
            return result;
        var extensions = new ExtensionProperties[count];
        fixed (ExtensionProperties* first = extensions)
        {
            if (vk.EnumerateDeviceExtensionProperties(device, (byte*)null, &count, first) != Result.Success)
                return result;
            for (int i = 0; i < count; i++)
                if (Marshal.PtrToStringUTF8((nint)first[i].ExtensionName) is { } name)
                    result.Add(name);
        }
        return result;
    }

    private static VideoCodecOperationFlagsKHR GetQueueOperations(Vk vk, PhysicalDevice device)
    {
        uint count = 0;
        vk.GetPhysicalDeviceQueueFamilyProperties2(device, &count, null);
        var families = new QueueFamilyProperties2[count];
        var videos = new QueueFamilyVideoPropertiesKHR[count];
        var operations = (VideoCodecOperationFlagsKHR)0;
        fixed (QueueFamilyProperties2* first = families)
        fixed (QueueFamilyVideoPropertiesKHR* video = videos)
        {
            for (int i = 0; i < count; i++)
            {
                video[i].SType = StructureType.QueueFamilyVideoPropertiesKhr;
                first[i].SType = StructureType.QueueFamilyProperties2;
                first[i].PNext = &video[i];
            }
            vk.GetPhysicalDeviceQueueFamilyProperties2(device, &count, first);
            for (int i = 0; i < count; i++)
                if ((first[i].QueueFamilyProperties.QueueFlags & (QueueFlags.VideoEncodeBitKhr | QueueFlags.TransferBit)) ==
                    (QueueFlags.VideoEncodeBitKhr | QueueFlags.TransferBit))
                    operations |= video[i].VideoCodecOperations;
        }
        return operations;
    }
}
