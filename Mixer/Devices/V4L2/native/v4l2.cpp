#include <linux/videodev2.h>
#include <sys/ioctl.h>
#include <sys/mman.h>
#include <fcntl.h>
#include <poll.h>
#include <unistd.h>
#include <cerrno>
#include <cstdint>
#include <cstring>
#include <memory>
#include <new>
#ifdef HK_V4L2_JPEG
#include "mjpeg.h"
#endif

namespace {
constexpr auto capture = V4L2_BUF_TYPE_VIDEO_CAPTURE;
constexpr unsigned formats[] = { V4L2_PIX_FMT_NV12, V4L2_PIX_FMT_YUYV, V4L2_PIX_FMT_UYVY };

unsigned selectFormat(unsigned selected, unsigned candidate)
{
    for (unsigned format : formats)
        if (candidate == format && (!selected || selected == V4L2_PIX_FMT_MJPEG || format == V4L2_PIX_FMT_NV12))
            return format;
#ifdef HK_V4L2_JPEG
    if (!selected && candidate == V4L2_PIX_FMT_MJPEG && jpegAvailable())
        return candidate;
#endif
    return selected;
}

bool validLayout(const v4l2_pix_format& p)
{
    if (!p.width || !p.height || p.width > 8192 || p.height > 8192 ||
        ((p.width | p.height) & 1) || p.field == V4L2_FIELD_ALTERNATE)
        return false;
    if (p.pixelformat == V4L2_PIX_FMT_MJPEG)
        return selectFormat(0, p.pixelformat) != 0;
    return selectFormat(0, p.pixelformat) &&
           p.bytesperline >= p.width * (p.pixelformat == V4L2_PIX_FMT_NV12 ? 1u : 2u);
}

struct Mapping {
    void* address = MAP_FAILED;
    unsigned size = 0;
};

struct Camera {
    int fd = -1;
    bool started = false;
    v4l2_pix_format layout{};
    Mapping buffers[4];
    unsigned count = 0;

    ~Camera() {
        if (started) {
            auto type = capture;
            ioctl(fd, VIDIOC_STREAMOFF, &type);
        }
        for (auto& buffer : buffers)
            if (buffer.address != MAP_FAILED)
                munmap(buffer.address, buffer.size);
        if (fd >= 0) close(fd);
    }
};

int setup(Camera& camera, const char* path, v4l2_capability& caps)
{
    camera.fd = open(path, O_RDWR | O_CLOEXEC | O_NONBLOCK | O_NOFOLLOW);
    if (camera.fd < 0 || ioctl(camera.fd, VIDIOC_QUERYCAP, &caps) < 0)
        return -errno;
    const unsigned flags = caps.capabilities & V4L2_CAP_DEVICE_CAPS ? caps.device_caps : caps.capabilities;
    if (!(flags & V4L2_CAP_VIDEO_CAPTURE) || !(flags & V4L2_CAP_STREAMING))
        return -ENOTSUP;
    unsigned selected = 0;
    for (unsigned index = 0; ; ++index) {
        v4l2_fmtdesc desc{};
        desc.type = capture;
        desc.index = index;
        if (ioctl(camera.fd, VIDIOC_ENUM_FMT, &desc) < 0) {
            if (errno != EINVAL) return -errno;
            break;
        }
        selected = selectFormat(selected, desc.pixelformat);
    }
    camera.layout.pixelformat = selected;
    return selected ? 0 : -ENOTSUP;
}

int start(Camera& camera, int width, int height, int fps)
{
    const int fd = camera.fd;
    v4l2_format request{};
    request.type = capture;
    request.fmt.pix.width = width;
    request.fmt.pix.height = height;
    request.fmt.pix.pixelformat = camera.layout.pixelformat;
    request.fmt.pix.field = V4L2_FIELD_NONE;
    if (ioctl(fd, VIDIOC_S_FMT, &request) < 0) return -errno;
    const auto& p = request.fmt.pix;
    if (p.pixelformat != camera.layout.pixelformat || !validLayout(p))
        return -ENOTSUP;
    camera.layout = p;

    v4l2_streamparm params{};
    params.type = capture;
    if (ioctl(fd, VIDIOC_G_PARM, &params) == 0 &&
        (params.parm.capture.capability & V4L2_CAP_TIMEPERFRAME)) {
        params.parm.capture.timeperframe = {1, static_cast<unsigned>(fps)};
        if (ioctl(fd, VIDIOC_S_PARM, &params) < 0 && errno != EINVAL)
            return -errno;
    }

    v4l2_requestbuffers req{};
    req.count = 4;
    req.type = capture;
    req.memory = V4L2_MEMORY_MMAP;
    if (ioctl(fd, VIDIOC_REQBUFS, &req) < 0) return -errno;
    if (!req.count || req.count > 4) return -ENOBUFS;
    camera.count = req.count;
    for (unsigned i = 0; i < camera.count; ++i) {
        v4l2_buffer b{};
        b.index = i;
        b.type = capture;
        b.memory = V4L2_MEMORY_MMAP;
        if (ioctl(fd, VIDIOC_QUERYBUF, &b) < 0) return -errno;
        Mapping& mapping = camera.buffers[i];
        mapping.size = b.length;
        mapping.address = mmap(nullptr, b.length, PROT_READ | PROT_WRITE, MAP_SHARED, fd, b.m.offset);
        if (mapping.address == MAP_FAILED || ioctl(fd, VIDIOC_QBUF, &b) < 0) return -errno;
    }
    auto type = capture;
    if (ioctl(fd, VIDIOC_STREAMON, &type) < 0) return -errno;
    camera.started = true;
    return 0;
}

// Strip driver padding. Packed 4:2:2 needs a vertical chroma average for 4:2:0.
int convert(const v4l2_pix_format& p, const uint8_t* source, unsigned length, uint8_t* output)
{
    if (!validLayout(p) || !source || !output) return -EINVAL;
#ifdef HK_V4L2_JPEG
    if (p.pixelformat == V4L2_PIX_FMT_MJPEG)
        return convertJpeg(p.width, p.height, source, length, output);
#endif
    const size_t width = p.width, height = p.height, stride = p.bytesperline;
    const bool nv12 = p.pixelformat == V4L2_PIX_FMT_NV12;
    const size_t rows = nv12 ? height + height / 2 : height;
    const size_t rowBytes = nv12 ? width : width * 2;
    if (length < rowBytes || (rows - 1) > (length - rowBytes) / stride) return -EMSGSIZE;
    if (nv12) {
        for (size_t y = 0; y < rows; ++y)
            std::memcpy(output + y * width, source + y * stride, width);
    } else {
        const size_t luma = p.pixelformat == V4L2_PIX_FMT_YUYV ? 0 : 1;
        for (size_t y = 0; y < height; y += 2) {
            const auto* top = source + y * stride;
            const auto* bottom = top + stride;
            auto* destination = output + y * width;
            auto* uv = output + (height + y / 2) * width;
            for (size_t x = 0; x < width; ++x) {
                destination[x] = top[2 * x + luma];
                destination[width + x] = bottom[2 * x + luma];
                size_t c = 2 * x + 1 - luma;
                uv[x] = (top[c] + bottom[c] + 1) / 2;
            }
        }
    }
    if (p.quantization == V4L2_QUANTIZATION_FULL_RANGE ||
        (p.quantization == V4L2_QUANTIZATION_DEFAULT && p.colorspace == V4L2_COLORSPACE_JPEG)) {
        const size_t area = width * height;
        for (size_t i = 0; i < area + area / 2; ++i)
            output[i] = 16 + (output[i] * (i < area ? 219 : 224) + 127) / 255;
    }
    return 1;
}
}

extern "C" int hk_v4l2_probe(const char* path, char* name, int capacity)
{
    Camera camera;
    v4l2_capability caps{};
    int result = setup(camera, path, caps);
    if (result < 0) return result;
    if (capacity <= static_cast<int>(sizeof caps.card)) return -EINVAL;
    std::memcpy(name, caps.card, sizeof caps.card);
    name[sizeof caps.card] = 0;
    return 0;
}

extern "C" int hk_v4l2_open(const char* path, int* width, int* height, int fps, int* bt709, Camera** handle)
{
    *handle = nullptr;
    std::unique_ptr<Camera> camera(new (std::nothrow) Camera);
    if (!camera) return -ENOMEM;
    v4l2_capability caps{};
    int result = setup(*camera, path, caps);
    if (result < 0) return result;
    result = start(*camera, *width, *height, fps);
    if (result < 0) return result;
    const auto& p = camera->layout;
    *width = p.width;
    *height = p.height;
    *bt709 = p.pixelformat != V4L2_PIX_FMT_MJPEG && (p.ycbcr_enc == V4L2_YCBCR_ENC_709 ||
        (p.ycbcr_enc == V4L2_YCBCR_ENC_DEFAULT && p.colorspace == V4L2_COLORSPACE_REC709));
    *handle = camera.release();
    return 0;
}

extern "C" void hk_v4l2_close(Camera* camera) { delete camera; }

// Return one copied frame, zero to recheck cancellation, or negative errno.
extern "C" int hk_v4l2_read(Camera* camera, uint8_t* output, int capacity)
{
    const auto& p = camera->layout;
    if (!output || capacity < 0 || static_cast<unsigned>(capacity) < p.width * p.height * 3 / 2)
        return -EINVAL;
    pollfd descriptor{camera->fd, POLLIN, 0};
    int ready = poll(&descriptor, 1, 100);
    if (ready < 0) return errno == EINTR ? 0 : -errno;
    if (!ready) return 0;
    if (descriptor.revents & (POLLERR | POLLHUP | POLLNVAL)) return -EIO;

    v4l2_buffer b{};
    b.type = capture;
    b.memory = V4L2_MEMORY_MMAP;
    if (ioctl(camera->fd, VIDIOC_DQBUF, &b) < 0)
        return errno == EAGAIN || errno == EINTR ? 0 : -errno;
    if (b.index >= camera->count) return -EIO;
    const auto& mapping = camera->buffers[b.index];
    int result = 0;
    if (!(b.flags & V4L2_BUF_FLAG_ERROR)) {
        result = b.bytesused > mapping.size ? -EIO :
            convert(p, static_cast<const uint8_t*>(mapping.address), b.bytesused, output);
    }
    if (ioctl(camera->fd, VIDIOC_QBUF, &b) < 0) return -errno;
    return result;
}
