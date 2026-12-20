#define VK_NO_PROTOTYPES
#ifdef _WIN32
#define VK_USE_PLATFORM_WIN32_KHR
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#define HK_EXPORT extern "C" __declspec(dllexport)
#else
#include <dlfcn.h>
#define HK_EXPORT extern "C" __attribute__((visibility("default")))
#endif
#include <cstdio>
#include "pyroenc.hpp"
#include <algorithm>
#include <cstring>
#include <memory>
#include <stdexcept>
#include <string>
#include <vector>

namespace {
void check(VkResult result)
{
    if (result != VK_SUCCESS)
        throw std::runtime_error("Vulkan operation failed: " + std::to_string(result));
}

template <typename T>
T resolve(PFN_vkVoidFunction function)
{
    if (!function)
        throw std::runtime_error("A required Vulkan entry point is unavailable.");
    return reinterpret_cast<T>(function);
}

#ifdef _WIN32
constexpr auto externalType = VK_EXTERNAL_MEMORY_HANDLE_TYPE_OPAQUE_WIN32_BIT;
constexpr auto externalExtension = VK_KHR_EXTERNAL_MEMORY_WIN32_EXTENSION_NAME;
#else
constexpr auto externalType = VK_EXTERNAL_MEMORY_HANDLE_TYPE_OPAQUE_FD_BIT;
constexpr auto externalExtension = VK_KHR_EXTERNAL_MEMORY_FD_EXTENSION_NAME;
#endif

struct SharedInput
{
    uint64_t allocationSize;
    uint32_t memoryType, width, height;
    intptr_t handle;
};

struct DirectImageReservation
{
    PyroEnc::Encoder &encoder;
    PyroEnc::EncoderDirectYCbCrImageInfo &image;
    bool owned = true;

    ~DirectImageReservation()
    {
        if (owned)
            encoder.discard_direct_ycbcr_image_info(image);
    }
};

class Session
{
public:
    uint32_t width, height;
    std::vector<uint8_t> packet;
    bool key = false;
    bool forceIdr = false;

    bool configure(uint32_t kbps, uint32_t gop)
    {
        return kbps && gop && static_cast<uint64_t>(kbps) * 1000 <= maxBitrate &&
            encoder->set_rate_control_info({kbps, kbps, 0, gop, PyroEnc::RateControlMode::CBR});
    }

    Session(uint32_t w, uint32_t h, bool hlg = false) : width(w), height(h), main10(hlg) {}
    void init(uint64_t adapter, bool hevc, uint32_t fps, uint32_t kbps);
    void encode(const uint8_t *pixels, int64_t timestamp);
    bool exportInput(const uint8_t *identity, SharedInput &info);
    ~Session();

private:
#ifdef _WIN32
    HMODULE loader = nullptr;
    HANDLE sharedHandle = nullptr;
#else
    void *loader = nullptr;
#endif
    const bool main10;
    VkFormat inputFormat() const
    {
        return main10 ? VK_FORMAT_G10X6_B10X6R10X6_2PLANE_420_UNORM_3PACK16 : VK_FORMAT_G8_B8R8_2PLANE_420_UNORM;
    }
    uint64_t maxBitrate = 0;
    PFN_vkGetInstanceProcAddr instanceProc = nullptr;
    PFN_vkGetDeviceProcAddr deviceProc = nullptr;
    VkInstance instance = VK_NULL_HANDLE;
    VkPhysicalDevice gpu = VK_NULL_HANDLE;
    VkDevice device = VK_NULL_HANDLE;
    VkQueue queue = VK_NULL_HANDLE;
    uint32_t family = 0;
    VkCommandPool pool = VK_NULL_HANDLE;
    VkCommandBuffer cmd = VK_NULL_HANDLE;
    VkBuffer upload = VK_NULL_HANDLE;
    VkDeviceMemory memory = VK_NULL_HANDLE;
    uint8_t *mapped = nullptr;
    size_t uploadSize = 0;
    bool shareable = false;
    VkBuffer input = VK_NULL_HANDLE;
    VkDeviceMemory inputMemory = VK_NULL_HANDLE;
    SharedInput shared{};
    std::unique_ptr<PyroEnc::Encoder> encoder;

    template <typename T> T global(const char *name)
    { return resolve<T>(instanceProc(VK_NULL_HANDLE, name)); }

    template <typename T> T physical(const char *name)
    { return resolve<T>(instanceProc(instance, name)); }

    template <typename T> T logical(const char *name)
    { return resolve<T>(deviceProc(device, name)); }

    void allocateUpload(size_t bytes);
};

#define GLOBAL(name) global<PFN_##name>(#name)
#define INSTANCE(name) physical<PFN_##name>(#name)
#define DEVICE(name) logical<PFN_##name>(#name)

void Session::init(uint64_t adapter, bool hevc, uint32_t fps, uint32_t kbps)
{
#ifdef _WIN32
    loader = LoadLibraryExW(L"vulkan-1.dll", nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
    if (loader)
        instanceProc = reinterpret_cast<PFN_vkGetInstanceProcAddr>(GetProcAddress(loader, "vkGetInstanceProcAddr"));
#else
    loader = dlopen("libvulkan.so.1", RTLD_NOW | RTLD_LOCAL);
    if (loader)
        instanceProc = reinterpret_cast<PFN_vkGetInstanceProcAddr>(dlsym(loader, "vkGetInstanceProcAddr"));
#endif
    if (!loader)
        throw std::runtime_error("The Vulkan loader is unavailable.");
    if (!instanceProc)
        throw std::runtime_error("vkGetInstanceProcAddr is unavailable.");

    VkApplicationInfo app{VK_STRUCTURE_TYPE_APPLICATION_INFO};
    app.apiVersion = VK_API_VERSION_1_3;
    VkInstanceCreateInfo instanceInfo{VK_STRUCTURE_TYPE_INSTANCE_CREATE_INFO};
    instanceInfo.pApplicationInfo = &app;
    check(GLOBAL(vkCreateInstance)(&instanceInfo, nullptr, &instance));
    deviceProc = INSTANCE(vkGetDeviceProcAddr);

    const char *extensions[] = {
        VK_KHR_VIDEO_QUEUE_EXTENSION_NAME, VK_KHR_VIDEO_ENCODE_QUEUE_EXTENSION_NAME, VK_KHR_PUSH_DESCRIPTOR_EXTENSION_NAME,
        hevc ? VK_KHR_VIDEO_ENCODE_H265_EXTENSION_NAME : VK_KHR_VIDEO_ENCODE_H264_EXTENSION_NAME
    };
    const auto operation = hevc ? VK_VIDEO_CODEC_OPERATION_ENCODE_H265_BIT_KHR : VK_VIDEO_CODEC_OPERATION_ENCODE_H264_BIT_KHR;
    uint32_t count = 0;
    check(INSTANCE(vkEnumeratePhysicalDevices)(instance, &count, nullptr));
    std::vector<VkPhysicalDevice> devices(count);
    check(INSTANCE(vkEnumeratePhysicalDevices)(instance, &count, devices.data()));
    for (auto candidate : devices)
    {
        VkPhysicalDeviceProperties props{};
        INSTANCE(vkGetPhysicalDeviceProperties)(candidate, &props);
        if (props.apiVersion < VK_API_VERSION_1_3)
            continue;
        if (adapter)
        {
#ifdef _WIN32
            VkPhysicalDeviceIDProperties id{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_ID_PROPERTIES};
#else
            VkPhysicalDeviceDrmPropertiesEXT id{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_DRM_PROPERTIES_EXT};
#endif
            VkPhysicalDeviceProperties2 query{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_PROPERTIES_2, &id};
            INSTANCE(vkGetPhysicalDeviceProperties2)(candidate, &query);
#ifdef _WIN32
            if (!id.deviceLUIDValid || std::memcmp(id.deviceLUID, &adapter, sizeof(adapter)) != 0)
                continue;
#else
            if (!id.hasRender || id.renderMajor != 226 || id.renderMinor != static_cast<int64_t>(adapter))
                continue;
#endif
        }
        uint32_t n = 0;
        check(INSTANCE(vkEnumerateDeviceExtensionProperties)(candidate, nullptr, &n, nullptr));
        std::vector<VkExtensionProperties> available(n);
        check(INSTANCE(vkEnumerateDeviceExtensionProperties)(candidate, nullptr, &n, available.data()));
        if (!std::all_of(std::begin(extensions), std::end(extensions), [&](const char *name) {
            return std::any_of(available.begin(), available.end(), [&](const auto &ext) {
                return std::strcmp(name, ext.extensionName) == 0;
            });
        }))
            continue;

        VkPhysicalDeviceVulkan13Features v13{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_1_3_FEATURES};
        VkPhysicalDeviceVulkan12Features v12{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_1_2_FEATURES, &v13};
        VkPhysicalDeviceFeatures2 features{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_FEATURES_2, &v12};
        INSTANCE(vkGetPhysicalDeviceFeatures2)(candidate, &features);
        if (!v13.synchronization2 || !v12.timelineSemaphore)
            continue;

        INSTANCE(vkGetPhysicalDeviceQueueFamilyProperties2)(candidate, &n, nullptr);
        std::vector<VkQueueFamilyVideoPropertiesKHR> video(n, {VK_STRUCTURE_TYPE_QUEUE_FAMILY_VIDEO_PROPERTIES_KHR});
        std::vector<VkQueueFamilyProperties2> queues(n);
        for (uint32_t i = 0; i < n; ++i)
            queues[i] = {VK_STRUCTURE_TYPE_QUEUE_FAMILY_PROPERTIES_2, &video[i]};
        INSTANCE(vkGetPhysicalDeviceQueueFamilyProperties2)(candidate, &n, queues.data());
        for (uint32_t i = 0; i < n; ++i)
        {
            const auto flags = queues[i].queueFamilyProperties.queueFlags;
            if (!(flags & VK_QUEUE_VIDEO_ENCODE_BIT_KHR) || !(flags & VK_QUEUE_TRANSFER_BIT) ||
                !(video[i].videoCodecOperations & operation))
                continue;

            VkVideoEncodeH264ProfileInfoKHR h264{VK_STRUCTURE_TYPE_VIDEO_ENCODE_H264_PROFILE_INFO_KHR};
            h264.stdProfileIdc = STD_VIDEO_H264_PROFILE_IDC_HIGH;
            VkVideoEncodeH265ProfileInfoKHR h265{VK_STRUCTURE_TYPE_VIDEO_ENCODE_H265_PROFILE_INFO_KHR};
            h265.stdProfileIdc = main10 ? STD_VIDEO_H265_PROFILE_IDC_MAIN_10 : STD_VIDEO_H265_PROFILE_IDC_MAIN;
            VkVideoProfileInfoKHR profile{VK_STRUCTURE_TYPE_VIDEO_PROFILE_INFO_KHR};
            profile.pNext = hevc ? static_cast<const void *>(&h265) : &h264;
            profile.videoCodecOperation = operation;
            profile.chromaSubsampling = VK_VIDEO_CHROMA_SUBSAMPLING_420_BIT_KHR;
            profile.lumaBitDepth = profile.chromaBitDepth = main10
                ? VK_VIDEO_COMPONENT_BIT_DEPTH_10_BIT_KHR : VK_VIDEO_COMPONENT_BIT_DEPTH_8_BIT_KHR;
            VkVideoEncodeH264CapabilitiesKHR caps264{VK_STRUCTURE_TYPE_VIDEO_ENCODE_H264_CAPABILITIES_KHR};
            VkVideoEncodeH265CapabilitiesKHR caps265{VK_STRUCTURE_TYPE_VIDEO_ENCODE_H265_CAPABILITIES_KHR};
            VkVideoEncodeCapabilitiesKHR encCaps{VK_STRUCTURE_TYPE_VIDEO_ENCODE_CAPABILITIES_KHR};
            encCaps.pNext = hevc ? static_cast<void *>(&caps265) : &caps264;
            VkVideoCapabilitiesKHR caps{VK_STRUCTURE_TYPE_VIDEO_CAPABILITIES_KHR, &encCaps};
            if (INSTANCE(vkGetPhysicalDeviceVideoCapabilitiesKHR)(candidate, &profile, &caps) != VK_SUCCESS ||
                width < caps.minCodedExtent.width || height < caps.minCodedExtent.height ||
                width > caps.maxCodedExtent.width || height > caps.maxCodedExtent.height ||
                static_cast<uint64_t>(kbps) * 1000 > encCaps.maxBitrate ||
                !(encCaps.rateControlModes & VK_VIDEO_ENCODE_RATE_CONTROL_MODE_CBR_BIT_KHR))
                continue;
            shareable = std::any_of(available.begin(), available.end(), [](const auto &ext) {
                return std::strcmp(ext.extensionName, externalExtension) == 0;
            });
            maxBitrate = encCaps.maxBitrate;
            gpu = candidate;
            family = i;
            break;
        }
        if (gpu)
            break;
    }
    if (!gpu)
        throw std::runtime_error("No Vulkan Video encode device supports this codec, size and bitrate.");

    float priority = 1.0f;
    VkDeviceQueueCreateInfo queueInfo{VK_STRUCTURE_TYPE_DEVICE_QUEUE_CREATE_INFO};
    queueInfo.queueFamilyIndex = family;
    queueInfo.queueCount = 1;
    queueInfo.pQueuePriorities = &priority;
    VkPhysicalDeviceVulkan13Features v13{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_1_3_FEATURES};
    v13.synchronization2 = VK_TRUE;
    VkPhysicalDeviceVulkan12Features v12{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_VULKAN_1_2_FEATURES, &v13};
    v12.timelineSemaphore = VK_TRUE;
    VkDeviceCreateInfo create{VK_STRUCTURE_TYPE_DEVICE_CREATE_INFO, &v12};
    create.queueCreateInfoCount = 1;
    create.pQueueCreateInfos = &queueInfo;
    std::vector<const char *> enabled(std::begin(extensions), std::end(extensions));
    if (shareable) enabled.push_back(externalExtension);
    create.enabledExtensionCount = static_cast<uint32_t>(enabled.size());
    create.ppEnabledExtensionNames = enabled.data();
    if (shareable && INSTANCE(vkCreateDevice)(gpu, &create, nullptr, &device) != VK_SUCCESS)
    {
        shareable = false;
        --create.enabledExtensionCount;
    }
    if (!shareable)
        check(INSTANCE(vkCreateDevice)(gpu, &create, nullptr, &device));
    DEVICE(vkGetDeviceQueue)(device, family, 0, &queue);
    VkCommandPoolCreateInfo poolInfo{VK_STRUCTURE_TYPE_COMMAND_POOL_CREATE_INFO};
    poolInfo.flags = VK_COMMAND_POOL_CREATE_RESET_COMMAND_BUFFER_BIT;
    poolInfo.queueFamilyIndex = family;
    check(DEVICE(vkCreateCommandPool)(device, &poolInfo, nullptr, &pool));
    VkCommandBufferAllocateInfo commandInfo{VK_STRUCTURE_TYPE_COMMAND_BUFFER_ALLOCATE_INFO};
    commandInfo.commandPool = pool;
    commandInfo.commandBufferCount = 1;
    check(DEVICE(vkAllocateCommandBuffers)(device, &commandInfo, &cmd));

    PyroEnc::EncoderDirectYCbCrInfo color{};
    color.ycbcr_conversion = main10 ? VK_SAMPLER_YCBCR_MODEL_CONVERSION_YCBCR_2020
                                    : VK_SAMPLER_YCBCR_MODEL_CONVERSION_YCBCR_709;
    color.ycbcr_range = VK_SAMPLER_YCBCR_RANGE_ITU_NARROW;
    color.chroma_location_x = VK_CHROMA_LOCATION_MIDPOINT;
    color.chroma_location_y = VK_CHROMA_LOCATION_MIDPOINT;
    color.color_space = main10 ? VK_COLOR_SPACE_HDR10_HLG_EXT : VK_COLOR_SPACE_SRGB_NONLINEAR_KHR;
    PyroEnc::EncoderCreateInfo info{};
    info.get_instance_proc_addr = instanceProc;
    info.instance = instance;
    info.gpu = gpu;
    info.device = device;
    info.conversion_queue = info.encode_queue = {queue, family};
    info.width = width;
    info.height = height;
    info.profile = main10 ? PyroEnc::Profile::H265_Main10 :
                   hevc ? PyroEnc::Profile::H265_Main : PyroEnc::Profile::H264_High;
    info.frame_rate_num = fps;
    info.frame_rate_den = 1;
    info.direct_ycbcr_info = &color;
    info.hints.tuning = VK_VIDEO_ENCODE_TUNING_MODE_ULTRA_LOW_LATENCY_KHR;
    info.hints.content = VK_VIDEO_ENCODE_CONTENT_RENDERED_BIT_KHR;
    info.hints.usage = VK_VIDEO_ENCODE_USAGE_STREAMING_BIT_KHR;
    encoder = std::make_unique<PyroEnc::Encoder>();
    if (encoder->init_encoder(info) != PyroEnc::Result::Success ||
        !configure(kbps, fps * 2))
        throw std::runtime_error("Could not initialize the Vulkan Video encoder.");
}

void Session::allocateUpload(size_t bytes)
{
    VkBufferCreateInfo buffer{VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO};
    buffer.size = bytes;
    buffer.usage = VK_BUFFER_USAGE_TRANSFER_SRC_BIT;
    check(DEVICE(vkCreateBuffer)(device, &buffer, nullptr, &upload));
    VkMemoryRequirements requirements{};
    DEVICE(vkGetBufferMemoryRequirements)(device, upload, &requirements);
    VkPhysicalDeviceMemoryProperties properties{};
    INSTANCE(vkGetPhysicalDeviceMemoryProperties)(gpu, &properties);
    uint32_t index = 0;
    const auto host = VK_MEMORY_PROPERTY_HOST_VISIBLE_BIT | VK_MEMORY_PROPERTY_HOST_COHERENT_BIT;
    for (; index < properties.memoryTypeCount; ++index)
        if ((requirements.memoryTypeBits & (1u << index)) &&
            (properties.memoryTypes[index].propertyFlags & host) == host)
            break;
    if (index == properties.memoryTypeCount)
        throw std::runtime_error("No host-coherent Vulkan upload memory is available.");
    VkMemoryAllocateInfo allocate{VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO};
    allocate.allocationSize = requirements.size;
    allocate.memoryTypeIndex = index;
    check(DEVICE(vkAllocateMemory)(device, &allocate, nullptr, &memory));
    check(DEVICE(vkBindBufferMemory)(device, upload, memory, 0));
    void *data = nullptr;
    check(DEVICE(vkMapMemory)(device, memory, 0, bytes, 0, &data));
    mapped = static_cast<uint8_t *>(data);
    uploadSize = bytes;
}

// One device-local allocation per synchronous encoder. The compositor imports
// it once and writes padded BT.709 directly. Never export across adapter/driver IDs.
bool Session::exportInput(const uint8_t *identity, SharedInput &info)
{
    if (!shareable) return false;
    VkPhysicalDeviceIDProperties id{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_ID_PROPERTIES};
    VkPhysicalDeviceProperties2 query{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_PROPERTIES_2, &id};
    INSTANCE(vkGetPhysicalDeviceProperties2)(gpu, &query);
    if (std::memcmp(id.deviceUUID, identity, VK_UUID_SIZE) ||
        std::memcmp(id.driverUUID, identity + VK_UUID_SIZE, VK_UUID_SIZE)) return false;

    if (!inputMemory)
    {
        shareable = false; // On a partial initialization failure keep using the packed path.
        VkPhysicalDeviceExternalBufferInfo probe{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_EXTERNAL_BUFFER_INFO};
        probe.usage = VK_BUFFER_USAGE_STORAGE_BUFFER_BIT | VK_BUFFER_USAGE_TRANSFER_SRC_BIT;
        probe.handleType = externalType;
        VkExternalBufferProperties props{VK_STRUCTURE_TYPE_EXTERNAL_BUFFER_PROPERTIES};
        INSTANCE(vkGetPhysicalDeviceExternalBufferProperties)(gpu, &probe, &props);
        constexpr auto required = VK_EXTERNAL_MEMORY_FEATURE_EXPORTABLE_BIT | VK_EXTERNAL_MEMORY_FEATURE_IMPORTABLE_BIT;
        if ((props.externalMemoryProperties.externalMemoryFeatures & required) != required) return false;

        PyroEnc::EncoderDirectYCbCrImageInfo image{};
        if (encoder->allocate_direct_ycbcr_image_info(image) != PyroEnc::Result::Success) return false;
        DirectImageReservation reservation{*encoder, image};
        if (image.image_format != inputFormat() || image.num_planes != 2 ||
            image.padded_width < width || image.padded_height < height ||
            image.padded_width % (main10 ? 2 : 4) || image.padded_height % 2) return false;
        shared.width = image.padded_width;
        shared.height = image.padded_height;
        VkExternalMemoryBufferCreateInfo ext{VK_STRUCTURE_TYPE_EXTERNAL_MEMORY_BUFFER_CREATE_INFO};
        ext.handleTypes = externalType;
        VkBufferCreateInfo buffer{VK_STRUCTURE_TYPE_BUFFER_CREATE_INFO, &ext};
        buffer.size = VkDeviceSize(shared.width) * shared.height * 3 / (main10 ? 1 : 2);
        buffer.usage = probe.usage;
        check(DEVICE(vkCreateBuffer)(device, &buffer, nullptr, &input));
        VkMemoryRequirements req{};
        DEVICE(vkGetBufferMemoryRequirements)(device, input, &req);
        VkPhysicalDeviceMemoryProperties types{};
        INSTANCE(vkGetPhysicalDeviceMemoryProperties)(gpu, &types);
        uint32_t i = 0;
        for (; i < types.memoryTypeCount; ++i)
            if ((req.memoryTypeBits & (1u << i)) &&
                (types.memoryTypes[i].propertyFlags & VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT)) break;
        if (i == types.memoryTypeCount) return false;
        VkMemoryDedicatedAllocateInfo dedicated{VK_STRUCTURE_TYPE_MEMORY_DEDICATED_ALLOCATE_INFO};
        dedicated.buffer = input;
        VkExportMemoryAllocateInfo exportInfo{VK_STRUCTURE_TYPE_EXPORT_MEMORY_ALLOCATE_INFO, &dedicated};
        exportInfo.handleTypes = externalType;
        VkMemoryAllocateInfo alloc{VK_STRUCTURE_TYPE_MEMORY_ALLOCATE_INFO, &exportInfo};
        shared.allocationSize = alloc.allocationSize = req.size;
        shared.memoryType = alloc.memoryTypeIndex = i;
        check(DEVICE(vkAllocateMemory)(device, &alloc, nullptr, &inputMemory));
        check(DEVICE(vkBindBufferMemory)(device, input, inputMemory, 0));
        shareable = true;
    }
    info = shared;
#ifdef _WIN32
    VkMemoryGetWin32HandleInfoKHR request{VK_STRUCTURE_TYPE_MEMORY_GET_WIN32_HANDLE_INFO_KHR};
    request.memory = inputMemory;
    request.handleType = externalType;
    if (!sharedHandle)
        check(DEVICE(vkGetMemoryWin32HandleKHR)(device, &request, &sharedHandle));
    HANDLE duplicate = nullptr;
    if (!DuplicateHandle(GetCurrentProcess(), sharedHandle, GetCurrentProcess(), &duplicate,
                         0, FALSE, DUPLICATE_SAME_ACCESS)) return false;
    info.handle = reinterpret_cast<intptr_t>(duplicate);
#else
    VkMemoryGetFdInfoKHR request{VK_STRUCTURE_TYPE_MEMORY_GET_FD_INFO_KHR};
    request.memory = inputMemory;
    request.handleType = externalType;
    int fd = -1;
    check(DEVICE(vkGetMemoryFdKHR)(device, &request, &fd));
    info.handle = fd;
#endif
    return true;
}

void Session::encode(const uint8_t *pixels, int64_t timestamp)
{
    PyroEnc::EncoderDirectYCbCrImageInfo image{};
    if (encoder->allocate_direct_ycbcr_image_info(image) != PyroEnc::Result::Success)
        throw std::runtime_error("No Vulkan Video input image is available.");
    DirectImageReservation reservation{*encoder, image};
    if (image.image_format != inputFormat() || image.num_planes != 2 ||
        image.padded_width < width || image.padded_height < height ||
        ((image.padded_width | image.padded_height) & 1))
        throw std::runtime_error("The Vulkan Video device did not supply the requested two-plane input format.");
    const uint32_t sampleBytes = main10 ? 2 : 1;
    const uint32_t rowBytes = width * sampleBytes, pitch = image.padded_width * sampleBytes;
    const size_t luma = size_t(pitch) * image.padded_height;
    const size_t size = luma + luma / 2;
    if (!pixels && (!input || !shareable || shared.width != image.padded_width || shared.height != image.padded_height))
        throw std::runtime_error("Vulkan Video shared input is unavailable.");
    if (pixels)
    {
        if (!upload)
            allocateUpload(size);
        if (size != uploadSize)
            throw std::runtime_error("The Vulkan Video input image size changed.");
        // Replicate the final luma pixel or chroma pair through the coded padding.
        auto copyPlane = [&](uint8_t *dst, const uint8_t *src, uint32_t rows, uint32_t paddedRows, uint32_t pixelBytes) {
            for (uint32_t y = 0; y < paddedRows; ++y)
            {
                const auto *row = src + size_t(std::min(y, rows - 1)) * rowBytes;
                std::memcpy(dst, row, rowBytes);
                for (uint32_t x = rowBytes; x < pitch; x += pixelBytes)
                    std::memcpy(dst + x, row + rowBytes - pixelBytes, pixelBytes);
                dst += pitch;
            }
        };
        copyPlane(mapped, pixels, height, image.padded_height, sampleBytes);
        copyPlane(mapped + luma, pixels + size_t(rowBytes) * height, height / 2, image.padded_height / 2, sampleBytes * 2);
    }

    check(DEVICE(vkResetCommandBuffer)(cmd, 0));
    VkCommandBufferBeginInfo begin{VK_STRUCTURE_TYPE_COMMAND_BUFFER_BEGIN_INFO};
    begin.flags = VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT;
    check(DEVICE(vkBeginCommandBuffer)(cmd, &begin));
    VkImageMemoryBarrier2 barrier{VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER_2};
    barrier.dstStageMask = VK_PIPELINE_STAGE_2_COPY_BIT;
    barrier.dstAccessMask = VK_ACCESS_2_TRANSFER_WRITE_BIT;
    barrier.oldLayout = VK_IMAGE_LAYOUT_UNDEFINED;
    barrier.newLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
    barrier.srcQueueFamilyIndex = barrier.dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
    barrier.image = image.image;
    barrier.subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
    VkDependencyInfo deps{VK_STRUCTURE_TYPE_DEPENDENCY_INFO};
    VkBufferMemoryBarrier2 acquire{VK_STRUCTURE_TYPE_BUFFER_MEMORY_BARRIER_2};
    if (!pixels)
    {
        acquire.srcQueueFamilyIndex = VK_QUEUE_FAMILY_EXTERNAL;
        acquire.dstQueueFamilyIndex = family;
        acquire.dstStageMask = VK_PIPELINE_STAGE_2_COPY_BIT;
        acquire.dstAccessMask = VK_ACCESS_2_TRANSFER_READ_BIT;
        acquire.buffer = input;
        acquire.size = VK_WHOLE_SIZE;
        deps.bufferMemoryBarrierCount = 1;
        deps.pBufferMemoryBarriers = &acquire;
    }
    deps.imageMemoryBarrierCount = 1;
    deps.pImageMemoryBarriers = &barrier;
    DEVICE(vkCmdPipelineBarrier2)(cmd, &deps);
    VkBufferImageCopy copies[2]{};
    copies[0].imageSubresource = {VK_IMAGE_ASPECT_PLANE_0_BIT, 0, 0, 1};
    copies[0].imageExtent = {image.padded_width, image.padded_height, 1};
    copies[1].bufferOffset = luma;
    copies[1].imageSubresource = {VK_IMAGE_ASPECT_PLANE_1_BIT, 0, 0, 1};
    copies[1].imageExtent = {image.padded_width / 2, image.padded_height / 2, 1};
    DEVICE(vkCmdCopyBufferToImage)(cmd, pixels ? upload : input, image.image, VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL, 2, copies);
    if (!pixels)
    {
        std::swap(acquire.srcQueueFamilyIndex, acquire.dstQueueFamilyIndex);
        std::swap(acquire.srcStageMask, acquire.dstStageMask);
        std::swap(acquire.srcAccessMask, acquire.dstAccessMask);
    }
    barrier.srcStageMask = VK_PIPELINE_STAGE_2_COPY_BIT;
    barrier.srcAccessMask = VK_ACCESS_2_TRANSFER_WRITE_BIT;
    barrier.dstStageMask = VK_PIPELINE_STAGE_2_VIDEO_ENCODE_BIT_KHR;
    barrier.dstAccessMask = VK_ACCESS_2_VIDEO_ENCODE_READ_BIT_KHR;
    barrier.oldLayout = VK_IMAGE_LAYOUT_TRANSFER_DST_OPTIMAL;
    barrier.newLayout = VK_IMAGE_LAYOUT_VIDEO_ENCODE_SRC_KHR;
    DEVICE(vkCmdPipelineBarrier2)(cmd, &deps);
    check(DEVICE(vkEndCommandBuffer)(cmd));
    VkCommandBufferSubmitInfo command{VK_STRUCTURE_TYPE_COMMAND_BUFFER_SUBMIT_INFO};
    command.commandBuffer = cmd;
    VkSubmitInfo2 submit{VK_STRUCTURE_TYPE_SUBMIT_INFO_2};
    submit.commandBufferInfoCount = 1;
    submit.pCommandBufferInfos = &command;
    check(DEVICE(vkQueueSubmit2)(queue, 1, &submit, VK_NULL_HANDLE));

    PyroEnc::EncodedFrame frame;
    // send_frame takes ownership of the reserved image, including on submission failure.
    reservation.owned = false;
    if (encoder->send_frame({image.proxy_image_view, width, height, timestamp, forceIdr}) != PyroEnc::Result::Success ||
        encoder->receive_encoded_frame(frame) != PyroEnc::Result::Success ||
        !frame.wait(5'000'000'000ull) || frame.get_status() != VK_QUERY_RESULT_STATUS_COMPLETE_KHR)
        throw std::runtime_error("Vulkan Video failed to encode the frame.");
    forceIdr = false;
    key = frame.is_idr();
    packet.clear();
    if (key)
    {
        auto header = static_cast<const uint8_t *>(encoder->get_encoded_parameters());
        packet.insert(packet.end(), header, header + encoder->get_encoded_parameters_size());
    }
    auto payload = static_cast<const uint8_t *>(frame.get_payload());
    const size_t payloadSize = frame.get_size();
    if (!payload || !payloadSize)
        throw std::runtime_error("Vulkan Video returned an empty frame.");
    packet.insert(packet.end(), payload, payload + payloadSize);
}

Session::~Session()
{
    if (device)
    {
        DEVICE(vkDeviceWaitIdle)(device);
        encoder.reset();
        if (pool) DEVICE(vkDestroyCommandPool)(device, pool, nullptr);
        if (input) DEVICE(vkDestroyBuffer)(device, input, nullptr);
        if (inputMemory) DEVICE(vkFreeMemory)(device, inputMemory, nullptr);
        if (mapped) DEVICE(vkUnmapMemory)(device, memory);
        if (upload) DEVICE(vkDestroyBuffer)(device, upload, nullptr);
        if (memory) DEVICE(vkFreeMemory)(device, memory, nullptr);
        DEVICE(vkDestroyDevice)(device, nullptr);
    }
    if (instance) INSTANCE(vkDestroyInstance)(instance, nullptr);
#ifdef _WIN32
    if (sharedHandle) CloseHandle(sharedHandle);
    if (loader) FreeLibrary(loader);
#else
    if (loader) dlclose(loader);
#endif
}

void report(char *error, size_t capacity, const std::exception &failure)
{
    if (capacity != 0)
        std::snprintf(error, capacity, "%s", failure.what());
}
}

static void *createSession(uint64_t adapter, bool main10,
    uint32_t hevc, uint32_t width, uint32_t height, uint32_t fps, uint32_t kbps, char *error, size_t capacity)
{
    try
    {
        auto session = std::make_unique<Session>(width, height, main10);
        session->init(adapter, hevc != 0, fps, kbps);
        return session.release();
    }
    catch (const std::exception &failure)
    {
        report(error, capacity, failure);
        return nullptr;
    }
}

// A separate symbol prevents old bridges from interpreting P010 as NV12.
HK_EXPORT void *hk_vulkan_video_create_hevc_hlg(uint64_t adapter,
    uint32_t width, uint32_t height, uint32_t fps, uint32_t kbps, char *error, size_t capacity)
{
    return createSession(adapter, true, 1, width, height, fps, kbps, error, capacity);
}

HK_EXPORT void *hk_vulkan_video_create_on_adapter(uint64_t adapter,
    uint32_t hevc, uint32_t width, uint32_t height, uint32_t fps, uint32_t kbps, char *error, size_t capacity)
{
    return createSession(adapter, false, hevc, width, height, fps, kbps, error, capacity);
}

HK_EXPORT void *hk_vulkan_video_create(
    uint32_t hevc, uint32_t width, uint32_t height, uint32_t fps, uint32_t kbps, char *error, size_t capacity)
{
    return hk_vulkan_video_create_on_adapter(0, hevc, width, height, fps, kbps, error, capacity);
}

HK_EXPORT int hk_vulkan_video_encode(void *handle, const uint8_t *pixels,
    int64_t timestamp, const uint8_t **data, size_t *size, int *key, char *error, size_t capacity)
{
    try
    {
        auto &session = *static_cast<Session *>(handle);
        session.encode(pixels, timestamp);
        *data = session.packet.data();
        *size = session.packet.size();
        *key = session.key;
        return 1;
    }
    catch (const std::exception &failure)
    {
        report(error, capacity, failure);
        return 0;
    }
}

HK_EXPORT int hk_vulkan_video_export_input(void *handle, const uint8_t *identity, SharedInput *info)
{
    try { return static_cast<Session *>(handle)->exportInput(identity, *info) ? 1 : 0; }
    catch (const std::exception &) { return 0; }
}

HK_EXPORT int hk_vulkan_video_configure(void *handle, uint32_t kbps, uint32_t gop)
{
    try
    {
        return static_cast<Session *>(handle)->configure(kbps, gop);
    }
    catch (const std::exception &)
    {
        return 0;
    }
}

HK_EXPORT void hk_vulkan_video_request_idr(void *handle)
{
    static_cast<Session *>(handle)->forceIdr = true;
}

HK_EXPORT void hk_vulkan_video_destroy(void *handle)
{
    delete static_cast<Session *>(handle);
}
