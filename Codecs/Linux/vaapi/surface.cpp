#include "../render_node.h"
#include "surface.h"
#include <cerrno>
#include <sys/socket.h>

extern "C" int hk_va_select_render_node(int number) noexcept {
    if (number < 128 || hkva::renderNode(number).number != number) return -1;
#ifdef VA_SURFACE_ATTRIB_MEM_TYPE_DRM_PRIME_2
    hkva::splitExports.store(true, std::memory_order_relaxed);
#endif
    return 0;
}

#ifdef VA_SURFACE_ATTRIB_MEM_TYPE_DRM_PRIME_2
using namespace hkva;

extern "C" int hk_va_surface_abi() noexcept { return sizeof(Layout); }

extern "C" void hk_va_surface_enable_split_nv12() noexcept {
    splitNv12Exports.store(true, std::memory_order_relaxed);
}

extern "C" AVBufferRef *hk_va_surface_pool(int width, int height, int hlg) noexcept {
    if (width < 2 || height < 2 || width > 8192 || height > 8192 || ((width | height) & 1)) return nullptr;
    AVBufferRef *device = nullptr;
    if (av_hwdevice_ctx_create(&device, AV_HWDEVICE_TYPE_VAAPI, hkva::renderNode().path, nullptr, 0) < 0)
        return nullptr;
    auto *pool = surfacePool(device, width, height, hlg != 0);
    av_buffer_unref(&device);
    return pool;
}

extern "C" void hk_va_surface_pool_release(AVBufferRef *pool) noexcept { av_buffer_unref(&pool); }

extern "C" Image *hk_va_surface_upload(AVBufferRef *pool, uint8_t *pixels, int size, Layout *layout) noexcept {
    const auto *frames = reinterpret_cast<AVHWFramesContext *>(pool->data);
    const bool hlg = frames->sw_format == AV_PIX_FMT_P010LE;
    const int stride = frames->width * (hlg ? 2 : 1);
    if (!pixels || size != stride * frames->height * 3 / 2) return nullptr;
    AVFrame *gpu = av_frame_alloc();
    AVFrame *cpu = av_frame_alloc();
    Image *image = nullptr;
    if (cpu && gpu && av_hwframe_get_buffer(pool, gpu, 0) >= 0) {
        cpu->format = frames->sw_format;
        cpu->width = frames->width;
        cpu->height = frames->height;
        cpu->linesize[0] = cpu->linesize[1] = stride;
        cpu->data[0] = pixels;
        cpu->data[1] = pixels + stride * frames->height;
        if (av_hwframe_transfer_data(gpu, cpu, 0) == 0) image = exportFrame(gpu, hlg);
    }
    av_frame_free(&cpu);
    av_frame_free(&gpu);
    if (image) *layout = image->layout;
    return image;
}

// A writer owns its VA display and normalization probe. Never publish an
// uninitialized surface; the callback must synchronize all external writes.
struct Writer {
    AVBufferRef *pool = nullptr;
    SdrConverter converter;
    ~Writer() { av_buffer_unref(&pool); }
};
using WritePlanes = int (*)(void *, const Layout *, int, int, uint64_t);

extern "C" Writer *hk_va_writer_create(int width, int height, int hlg) noexcept {
    std::unique_ptr<Writer> writer(new(std::nothrow) Writer);
    if (!writer || !(writer->pool = hk_va_surface_pool(width, height, hlg))) return nullptr;
    return writer.release();
}

extern "C" void hk_va_writer_release(Writer *writer) noexcept { delete writer; }

extern "C" Image *hk_va_writer_fill(Writer *writer, WritePlanes fill, void *user,
                                     int full, int bt709, Layout *layout) noexcept {
    AVFrame *gpu = av_frame_alloc();
    Image *image = nullptr;
    if (gpu && av_hwframe_get_buffer(writer->pool, gpu, 0) >= 0) {
        const auto *frames = reinterpret_cast<AVHWFramesContext *>(writer->pool->data);
        const bool hlg = frames->sw_format == AV_PIX_FMT_P010LE;
        image = exportFrame(gpu, hlg, true);
        if (image) {
            const bool split = image->uvFd >= 0;
            if (!fill(user, &image->layout, image->fd, split ? image->uvFd : image->fd,
                      split ? image->uvModifier : image->layout.modifier)) {
                image->release();
                image = nullptr;
            } else if (!hlg && (full || bt709)) {
                image->release();
                gpu->colorspace = bt709 ? AVCOL_SPC_BT709 : AVCOL_SPC_SMPTE170M;
                gpu->color_range = full ? AVCOL_RANGE_JPEG : AVCOL_RANGE_MPEG;
                image = writer->converter.convert(gpu);
            }
        }
    }
    av_frame_free(&gpu);
    if (image) *layout = image->layout;
    return image;
}

extern "C" Image *hk_va_surface_retain(Image *image) noexcept {
    ++image->references;
    return image;
}

extern "C" void hk_va_surface_release(Image *image) noexcept { image->release(); }
extern "C" int hk_va_surface_export(Image *image) noexcept {
    return image->uvFd < 0 ? fcntl(image->fd, F_DUPFD_CLOEXEC, 0) : -1;
}

extern "C" uint32_t hk_va_surface_uv_object(Image *image, uint64_t *modifier) noexcept {
    *modifier = image->uvModifier;
    return image->uvSize;
}

extern "C" int hk_va_surface_export_object(Image *image, int index) noexcept {
    const int fd = index == 0 ? image->fd : index == 1 ? image->uvFd : -1;
    return fd >= 0 ? fcntl(fd, F_DUPFD_CLOEXEC, 0) : -1;
}

static Image *importObjects(const Layout *layout, int fd, int uvFd, uint32_t uvSize, uint64_t uvModifier) noexcept {
    struct stat y{}, uv{};
    if (!layout || !layout->valid(uvSize) || fd < 0 || fstat(fd, &y) || y.st_size != layout->size ||
        (uvFd >= 0) != (uvSize != 0) || (uvSize && (fstat(uvFd, &uv) || uv.st_size != uvSize ||
            (y.st_dev == uv.st_dev && y.st_ino == uv.st_ino))))
        return nullptr;
    std::unique_ptr<Image> image(new(std::nothrow) Image);
    if (!image || !(image->frame = av_frame_alloc())) return nullptr;
    image->layout = *layout;
    image->fd = fcntl(fd, F_DUPFD_CLOEXEC, 0);
    if (image->fd < 0) return nullptr;
    if (uvSize) {
        image->uvFd = fcntl(uvFd, F_DUPFD_CLOEXEC, 0);
        if (image->uvFd < 0) return nullptr;
        image->uvSize = uvSize;
        image->uvModifier = uvModifier;
    }
    auto *pool = hk_va_surface_pool(int(layout->surfaceWidth), int(layout->surfaceHeight), layout->p010());
    if (!pool) return nullptr;
    bool ok = attach(image->frame, pool, image.get(), false);
    av_buffer_unref(&pool);
    return ok ? image.release() : nullptr;
}

extern "C" Image *hk_va_surface_import(const Layout *layout, int fd) noexcept {
    return importObjects(layout, fd, -1, 0, 0);
}

extern "C" Image *hk_va_surface_import_split(const Layout *layout, int fd, int uvFd,
                                              uint32_t uvSize, uint64_t uvModifier) noexcept {
    return uvFd >= 0 ? importObjects(layout, fd, uvFd, uvSize, uvModifier) : nullptr;
}

extern "C" int hk_va_surface_copy(Image *image, uint8_t *dest, int capacity) noexcept {
    const auto &l = image->layout;
    const int bytes = int(l.width) * (l.p010() ? 2 : 1);
    if (!dest || capacity < bytes * int(l.height) * 3 / 2) return -1;
    AVFrame *host = av_frame_alloc();
    if (!host) return -1;
    const auto format = l.p010() ? AV_PIX_FMT_P010LE : AV_PIX_FMT_NV12;
    host->format = format;
    bool ok = av_hwframe_transfer_data(host, image->frame, 0) >= 0 && host->format == format &&
        host->width >= int(l.width) && host->height >= int(l.height) &&
        host->linesize[0] >= bytes && host->linesize[1] >= bytes && host->data[0] && host->data[1];
    if (ok) {
        for (int plane = 0; plane < 2; ++plane)
            for (unsigned row = 0; row < (l.height >> plane); ++row) {
                std::memcpy(dest, host->data[plane] + size_t(row) * host->linesize[plane], bytes);
                dest += bytes;
            }
    }
    av_frame_free(&host);
    return ok ? 0 : -1;
}

// Trusted local peers only. One or two descriptors and one versioned
// header per Unix SOCK_SEQPACKET message. The sender controls slot lifetime.
namespace {
struct Packet {
    uint32_t signature = 0x484B444D, version = 1;
    Layout layout{};
};
struct SplitPacket {
    Packet base{};
    uint32_t uvSize = 0, reserved = 0;
    uint64_t uvModifier = 0;
};
static_assert(sizeof(Packet) == 56 && sizeof(SplitPacket) == 72);
}

extern "C" int hk_va_surface_send(Image *image, int socket) noexcept {
    SplitPacket packet{};
    const bool split = image->uvFd >= 0;
    const size_t length = split ? sizeof(packet) : sizeof(Packet);
    const int descriptors[] = {image->fd, image->uvFd};
    const size_t bytes = split ? sizeof(descriptors) : sizeof(int);
    packet.base.layout = image->layout;
    if (split) {
        packet.base.version = 2;
        packet.uvSize = image->uvSize;
        packet.uvModifier = image->uvModifier;
    }
    iovec data{&packet, length};
    alignas(cmsghdr) unsigned char ancillary[CMSG_SPACE(2 * sizeof(int))]{};
    msghdr msg{};
    msg.msg_iov = &data;
    msg.msg_iovlen = 1;
    msg.msg_control = ancillary;
    msg.msg_controllen = CMSG_SPACE(bytes);
    auto *header = CMSG_FIRSTHDR(&msg);
    header->cmsg_level = SOL_SOCKET;
    header->cmsg_type = SCM_RIGHTS;
    header->cmsg_len = CMSG_LEN(bytes);
    std::memcpy(CMSG_DATA(header), descriptors, bytes);
    ssize_t result;
    do { result = sendmsg(socket, &msg, MSG_NOSIGNAL | MSG_DONTWAIT); } while (result < 0 && errno == EINTR);
    return result == ssize_t(length) ? 0 : -1;
}

extern "C" Image *hk_va_surface_receive(int socket, Layout *layout) noexcept {
    SplitPacket packet{};
    iovec data{&packet, sizeof(packet)};
    alignas(cmsghdr) unsigned char ancillary[CMSG_SPACE(2 * sizeof(int))]{};
    msghdr msg{};
    msg.msg_iov = &data;
    msg.msg_iovlen = 1;
    msg.msg_control = ancillary;
    msg.msg_controllen = sizeof(ancillary);
    ssize_t result;
    do { result = recvmsg(socket, &msg, MSG_CMSG_CLOEXEC | MSG_DONTWAIT); } while (result < 0 && errno == EINTR);
    if (result < 0) return nullptr;
    // Even a truncated message can have installed descriptors in this process.
    const bool split = packet.base.version == 2;
    bool valid = (!split || supportsSplit(packet.base.layout.p010())) &&
        !(msg.msg_flags & (MSG_TRUNC | MSG_CTRUNC)) && packet.base.signature == 0x484B444D &&
        (split ? result == sizeof(packet) && packet.uvSize && !packet.reserved
               : result == sizeof(Packet) && packet.base.version == 1);
    int descriptors[2] = {-1, -1};
    int count = 0;
    for (auto *header = CMSG_FIRSTHDR(&msg); header; header = CMSG_NXTHDR(&msg, header)) {
        if (header->cmsg_level != SOL_SOCKET ||
            (header->cmsg_type != SCM_RIGHTS
#ifdef SCM_PIDFD
             && header->cmsg_type != SCM_PIDFD
#endif
            )) { valid = false; continue; }
        if (header->cmsg_type != SCM_RIGHTS || header->cmsg_len != CMSG_LEN((split ? 2 : 1) * sizeof(int))) valid = false;
        for (size_t i = 0; CMSG_LEN(i + sizeof(int)) <= header->cmsg_len; i += sizeof(int)) {
            int candidate;
            std::memcpy(&candidate, CMSG_DATA(header) + i, sizeof(candidate));
            if (count < 2) descriptors[count++] = candidate;
            else { close(candidate); valid = false; }
        }
    }
    auto *image = valid && count == (split ? 2 : 1)
        ? importObjects(&packet.base.layout, descriptors[0], descriptors[1], packet.uvSize, packet.uvModifier)
        : nullptr;
    for (int i = 0; i < count; ++i) close(descriptors[i]);
    if (image) *layout = packet.base.layout;
    return image;
}
#endif
