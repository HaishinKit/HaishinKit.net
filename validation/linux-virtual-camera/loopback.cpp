#include <linux/videodev2.h>
#include <sys/ioctl.h>
#include <fcntl.h>
#include <unistd.h>
#include <cassert>
#include <cerrno>
#include <cstdarg>
#include <cstring>

static bool active;
static int writes, closes;
static unsigned mode;

extern "C" int hk_fake_closes() { return closes; }
extern "C" int hk_fake_writes() { return writes; }

extern "C" int __wrap_open(const char* path, int flags, ...)
{
    assert(!active && (flags & O_NONBLOCK) && (flags & O_NOFOLLOW));
    assert(!std::strncmp(path, "/dev/video", 10));
    active = true;
    mode = path[10] - '0';
    return 42;
}

extern "C" int __wrap_ioctl(int fd, unsigned long request, ...)
{
    assert(active && fd == 42);
    va_list args;
    va_start(args, request);
    if (request == VIDIOC_QUERYCAP) {
        auto caps = va_arg(args, v4l2_capability*);
        std::strcpy(reinterpret_cast<char*>(caps->driver), mode == 1 ? "other" : "v4l2 loopback");
        caps->capabilities = V4L2_CAP_DEVICE_CAPS;
        caps->device_caps = V4L2_CAP_VIDEO_OUTPUT | V4L2_CAP_READWRITE;
    } else {
        assert(request == VIDIOC_S_FMT && mode != 1);
        auto format = va_arg(args, v4l2_format*);
        assert(format->type == V4L2_BUF_TYPE_VIDEO_OUTPUT);
        auto& layout = format->fmt.pix;
        assert(layout.width == (mode == 3 ? 4098u : 4u) && layout.height == 2 && layout.pixelformat == V4L2_PIX_FMT_NV12);
        if (mode == 2) layout.bytesperline += 4;
    }
    va_end(args);
    return 0;
}

extern "C" ssize_t __wrap_write(int fd, const void* data, size_t length)
{
    const unsigned char expected[] = {20, 21, 22, 23, 24, 25, 26, 27, 100, 110, 120, 130};
    assert(active && fd == 42 && length == sizeof(expected) && !std::memcmp(data, expected, length));
    ++writes;
    if (writes == 2 || writes == 6) { errno = EAGAIN; return -1; }
    if (writes == 4 || writes == 8) return length - 1;
    return length;
}

extern "C" int __wrap_close(int fd)
{
    assert(active && fd == 42);
    active = false;
    ++closes;
    return 0;
}
