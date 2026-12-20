#include <linux/videodev2.h>
#include <sys/ioctl.h>
#include <fcntl.h>
#include <unistd.h>
#include <cerrno>
#include <cstdint>
#include <cstring>
#include <memory>
#include <new>

namespace {
struct Output {
    int fd = -1;
    int bytes = 0;
    ~Output() { if (fd >= 0) close(fd); }
};

int connectOutput(Output& output, const char* path, v4l2_capability& caps)
{
    output.fd = open(path, O_RDWR | O_NONBLOCK | O_NOFOLLOW | O_CLOEXEC);
    if (output.fd < 0 || ioctl(output.fd, VIDIOC_QUERYCAP, &caps) < 0)
        return -errno;
    const unsigned flags = caps.capabilities & V4L2_CAP_DEVICE_CAPS ? caps.device_caps : caps.capabilities;
    const unsigned needed = V4L2_CAP_VIDEO_OUTPUT | V4L2_CAP_READWRITE;
    const char* driver = reinterpret_cast<const char*>(caps.driver);
    if ((flags & needed) != needed ||
        (std::strncmp(driver, "v4l2 loopback", sizeof(caps.driver)) &&
         std::strncmp(driver, "v4l2loopback", sizeof(caps.driver))))
        return -ENOTSUP;
    return 0;
}
}

extern "C" int hk_v4l2_output_probe(const char* path, char* name, int capacity)
{
    Output output;
    v4l2_capability caps{};
    if (!path || !name || capacity < static_cast<int>(sizeof(caps.card)) + 1)
        return -EINVAL;
    int result = connectOutput(output, path, caps);
    if (result < 0) return result;
    std::memcpy(name, caps.card, sizeof(caps.card));
    name[sizeof(caps.card)] = 0;
    return 0;
}

extern "C" int hk_v4l2_output_open(const char* path, int width, int height, Output** handle)
{
    if (!handle) return -EINVAL;
    *handle = nullptr;
    if (!path || width < 2 || height < 2 || width > 8192 || height > 8192 || ((width | height) & 1))
        return -EINVAL;
    std::unique_ptr<Output> output(new (std::nothrow) Output());
    if (!output) return -ENOMEM;
    v4l2_capability caps{};
    int result = connectOutput(*output, path, caps);
    if (result < 0) return result;

    v4l2_format request{};
    request.type = V4L2_BUF_TYPE_VIDEO_OUTPUT;
    auto& layout = request.fmt.pix;
    layout.width = width;
    layout.height = height;
    layout.pixelformat = V4L2_PIX_FMT_NV12;
    layout.field = V4L2_FIELD_NONE;
    layout.bytesperline = width;
    layout.sizeimage = width * height * 3 / 2;
    layout.colorspace = V4L2_COLORSPACE_SMPTE170M;
    output->bytes = layout.sizeimage;
    if (ioctl(output->fd, VIDIOC_S_FMT, &request) < 0) return -errno;
    if (layout.width != static_cast<unsigned>(width) || layout.height != static_cast<unsigned>(height) ||
        layout.pixelformat != V4L2_PIX_FMT_NV12 || layout.bytesperline != layout.width ||
        layout.sizeimage != static_cast<unsigned>(output->bytes) || layout.field != V4L2_FIELD_NONE)
        return -ENOTSUP;
    *handle = output.release();
    return 0;
}

extern "C" int hk_v4l2_output_write(Output* output, const uint8_t* pixels, int length)
{
    if (!output || !pixels || length != output->bytes) return -EINVAL;
    // Each write submits one frame. A retry of a partial write would create a second, corrupt frame.
    const ssize_t sent = write(output->fd, pixels, length);
    if (sent < 0) return errno == EAGAIN || errno == EINTR ? 0 : -errno;
    return sent == length ? 1 : -EIO;
}

extern "C" void hk_v4l2_output_close(Output* output)
{
    delete output;
}
