#pragma once
#include <atomic>
#include <cstdint>
#include <cstring>
#include <fcntl.h>
#include <memory>
#include <new>
#include <sys/stat.h>
#include <unistd.h>

extern "C" {
#include <libavutil/frame.h>
#include <libavutil/hwcontext.h>
#include <libavutil/hwcontext_vaapi.h>
#include <va/va_drmcommon.h>
}

// DRM PRIME 2 is optional. A build with older libva still provides the original CPU ABI.
#ifdef VA_SURFACE_ATTRIB_MEM_TYPE_DRM_PRIME_2
#ifndef VA_RT_FORMAT_YUV420_10
#define VA_RT_FORMAT_YUV420_10 VA_RT_FORMAT_YUV420_10BPP
#endif
namespace hkva {
// Older clients have no way to retrieve second-object metadata. Preserve
// their decoder's fallback behavior unless the updated bridge is negotiated.
inline std::atomic<bool> splitExports{false};
// The first split-aware SDK only queried UV metadata for P010.
inline std::atomic<bool> splitNv12Exports{false};
inline bool supportsSplit(bool p010) {
    return (p010 ? splitExports : splitNv12Exports).load(std::memory_order_relaxed);
}
struct Layout {
    uint32_t width, height, format, size;
    uint64_t modifier;
    uint32_t yOffset, yStride, uvOffset, uvStride, surfaceWidth, surfaceHeight;

    bool p010() const { return format == 2; } // VideoLayerFormat.P010HlgBt2020
    bool valid(uint32_t uvSize = 0) const {
        if (width < 2 || height < 2 || width > surfaceWidth || height > surfaceHeight ||
            surfaceWidth > 8192 || surfaceHeight > 8192 ||
            ((width | height | surfaceWidth | surfaceHeight) & 1) || (format != 0 && !p010()) ||
            (p010() && ((yOffset | yStride | uvOffset | uvStride) & 1)))
            return false;
        const uint32_t bytes = surfaceWidth * (p010() ? 2 : 1);
        return yStride >= bytes && uvStride >= bytes &&
            yOffset + uint64_t(yStride) * (surfaceHeight - 1) + bytes <= (uvSize ? size : uvOffset) &&
            uvOffset + uint64_t(uvStride) * (surfaceHeight / 2 - 1) + bytes <= (uvSize ? uvSize : size);
    }

    uint32_t fourcc() const { return p010() ? VA_FOURCC_P010 : VA_FOURCC_NV12; }
};
static_assert(sizeof(Layout) == 48);

// Keep the originating AVFrame alive as well as the fd. An fd alone keeps memory
// alive, but does not prevent libavcodec reusing its decoder-pool entry.
struct Image {
    std::atomic<unsigned> references{1};
    // One token per distinct exported picture, including imports held by an encoder.
    std::shared_ptr<void> decoderSlot;
    Layout layout{};
    AVFrame *frame = nullptr;
    // The optional chroma object has independent bounds and modifier.
    // Layout remains the original 48-byte ABI with offsets local to each object.
    int fd = -1, uvFd = -1;
    uint32_t uvSize = 0;
    uint64_t uvModifier = 0;
    bool valid() const { return layout.valid(uvSize) && (uvFd >= 0) == (uvSize != 0); }
    ~Image() {
        if (fd >= 0) close(fd);
        if (uvFd >= 0) close(uvFd);
        av_frame_free(&frame);
    }
    void release() { if (--references == 0) delete this; }
};

// Optional SDR conversion belongs to a single playback decoder. The VPP
// target pool uses its AVHWDeviceContext so VA surface IDs stay local.
struct Compositor;
struct SdrConverter {
    SdrConverter() noexcept;
    ~SdrConverter();
    Image *convert(AVFrame *source) noexcept;
private:
    std::unique_ptr<Compositor> processor;
    int width = 0, height = 0;
    unsigned verified = 0, unsupported = 0;
};

inline AVBufferRef *surfacePool(AVBufferRef *device, int width, int height, bool hlg) {
    auto *pool = av_hwframe_ctx_alloc(device);
    if (!pool) return nullptr;
    auto *frames = reinterpret_cast<AVHWFramesContext *>(pool->data);
    frames->format = AV_PIX_FMT_VAAPI;
    frames->sw_format = hlg ? AV_PIX_FMT_P010LE : AV_PIX_FMT_NV12;
    frames->width = width;
    frames->height = height;
    if (av_hwframe_ctx_init(pool) < 0) av_buffer_unref(&pool);
    return pool;
}

inline VADisplay display(AVBufferRef *pool) {
    auto *frames = reinterpret_cast<AVHWFramesContext *>(pool->data);
    return static_cast<AVVAAPIDeviceContext *>(frames->device_ctx->hwctx)->display;
}

inline Image *exportFrame(AVFrame *frame, bool p010, bool writable = false) {
    if (frame->crop_left || frame->crop_top || frame->crop_right >= size_t(frame->width) ||
        frame->crop_bottom >= size_t(frame->height)) return nullptr;
    const auto va = display(frame->hw_frames_ctx);
    auto id = static_cast<VASurfaceID>(reinterpret_cast<uintptr_t>(frame->data[3]));
    VADRMPRIMESurfaceDescriptor desc{};
    if (vaSyncSurface(va, id) != VA_STATUS_SUCCESS ||
        vaExportSurfaceHandle(va, id, VA_SURFACE_ATTRIB_MEM_TYPE_DRM_PRIME_2,
            (writable ? VA_EXPORT_SURFACE_READ_WRITE : VA_EXPORT_SURFACE_READ_ONLY) | VA_EXPORT_SURFACE_COMPOSED_LAYERS, &desc) != VA_STATUS_SUCCESS)
        return nullptr;
    // Normalize object order to Y, UV. Reject unreferenced objects, extra
    // compression planes and modifiers that require a different descriptor.
    auto discard = [&]() -> Image * {
        for (unsigned i = 0; i < desc.num_objects && i < 4; ++i) {
            int fd = desc.objects[i].fd;
            for (unsigned j = 0; j < i; ++j) if (desc.objects[j].fd == fd) fd = -1;
            if (fd >= 0) close(fd);
        }
        return nullptr;
    };
    const auto &layer = desc.layers[0];
    const auto yIndex = layer.object_index[0], uvIndex = layer.object_index[1];
    const bool split = desc.num_objects == 2;
    if (desc.num_layers != 1 || layer.num_planes != 2 ||
        (desc.num_objects != 1 && !(split && supportsSplit(p010))) ||
        yIndex >= desc.num_objects || uvIndex >= desc.num_objects || split != (yIndex != uvIndex))
        return discard();
    const auto &object = desc.objects[yIndex];
    const auto &uv = desc.objects[uvIndex];
    Layout layout{uint32_t(frame->width - frame->crop_right), uint32_t(frame->height - frame->crop_bottom),
        p010 ? 2u : 0u, object.size, object.drm_format_modifier, layer.offset[0], layer.pitch[0],
        layer.offset[1], layer.pitch[1], desc.width, desc.height};
    if (desc.fourcc != layout.fourcc() || layer.drm_format != layout.fourcc() ||
        !layout.valid(split ? uv.size : 0) || (split && (!uv.size || object.fd == uv.fd)) ||
        fcntl(object.fd, F_SETFD, FD_CLOEXEC) < 0 || (split && fcntl(uv.fd, F_SETFD, FD_CLOEXEC) < 0))
        return discard();
    std::unique_ptr<Image> image(new(std::nothrow) Image);
    if (!image) return discard();
    image->fd = object.fd;
    if (split) {
        image->uvFd = uv.fd;
        image->uvSize = uv.size;
        image->uvModifier = uv.drm_format_modifier;
    }
    image->layout = layout;
    image->frame = av_frame_clone(frame);
    return image->frame ? image.release() : nullptr;
}

// The encoder and decoder can have different VADisplays. A VASurfaceID is
// meaningful only on the display which created it, even on the same GPU.
struct Imported {
    VASurfaceID id = VA_INVALID_ID;
    AVBufferRef *pool = nullptr;
    Image *source = nullptr;
    ~Imported() {
        if (id != VA_INVALID_ID) vaDestroySurfaces(display(pool), &id, 1);
        av_buffer_unref(&pool);
        if (source) source->release();
    }
};

inline bool attach(AVFrame *frame, AVBufferRef *pool, Image *image, bool holdSource) {
    const auto &l = image->layout;
    VADRMPRIMESurfaceDescriptor desc{};
    desc.fourcc = l.fourcc();
    desc.width = l.surfaceWidth;
    desc.height = l.surfaceHeight;
    desc.num_objects = 1;
    desc.objects[0] = {image->fd, l.size, l.modifier};
    desc.num_layers = 1;
    auto &layer = desc.layers[0];
    if (image->uvFd >= 0) {
        desc.num_objects = 2;
        desc.objects[1] = {image->uvFd, image->uvSize, image->uvModifier};
        layer.object_index[1] = 1;
    }
    layer.drm_format = desc.fourcc;
    layer.num_planes = 2;
    layer.offset[0] = l.yOffset;
    layer.pitch[0] = l.yStride;
    layer.offset[1] = l.uvOffset;
    layer.pitch[1] = l.uvStride;
    VASurfaceAttrib attrs[2]{};
    attrs[0].type = VASurfaceAttribMemoryType;
    attrs[0].flags = VA_SURFACE_ATTRIB_SETTABLE;
    attrs[0].value.type = VAGenericValueTypeInteger;
    attrs[0].value.value.i = VA_SURFACE_ATTRIB_MEM_TYPE_DRM_PRIME_2;
    attrs[1].type = VASurfaceAttribExternalBufferDescriptor;
    attrs[1].flags = VA_SURFACE_ATTRIB_SETTABLE;
    attrs[1].value.type = VAGenericValueTypePointer;
    attrs[1].value.value.p = &desc;
    std::unique_ptr<Imported> binding(new(std::nothrow) Imported);
    if (!binding || !(binding->pool = av_buffer_ref(pool))) return false;
    VASurfaceID id = VA_INVALID_ID;
    if (vaCreateSurfaces(display(pool), l.p010() ? VA_RT_FORMAT_YUV420_10 : VA_RT_FORMAT_YUV420,
        desc.width, desc.height, &id, 1, attrs, 2) != VA_STATUS_SUCCESS || id == VA_INVALID_ID)
        return false;
    binding->id = id;
    if (holdSource) {
        ++image->references;
        binding->source = image;
    }
    frame->hw_frames_ctx = av_buffer_ref(pool);
    if (!frame->hw_frames_ctx) return false;
    frame->format = AV_PIX_FMT_VAAPI;
    frame->width = int(l.width);
    frame->height = int(l.height);
    frame->data[3] = reinterpret_cast<uint8_t *>(uintptr_t(binding->id));
    // libavcodec may retain B-frame input beyond the return from send_frame.
    frame->buf[0] = av_buffer_create(reinterpret_cast<uint8_t *>(&binding->id), sizeof(VASurfaceID),
        [](void *owner, uint8_t *) { delete static_cast<Imported *>(owner); },
        binding.get(), AV_BUFFER_FLAG_READONLY);
    if (!frame->buf[0]) return false;
    binding.release();
    return true;
}
}
#endif
