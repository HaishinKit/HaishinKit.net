// One pending picture. Once next_image succeeds only download may consume it.
#include <stdint.h>
#include <stddef.h>

typedef struct {
    const uint8_t *y, *uv;
    uint32_t width, height, depth, full_range, primaries, transfer, matrix;
    int64_t timestamp;
} Frame;

static int pending;
static Frame picture = { NULL, NULL, 4, 2, 8, 0, 2, 2, 6, 0 };
static const uint8_t pixels[12] = { 77 };

void *hk_vulkan_av1_create(char *error, size_t size) { return &pending; }
void hk_vulkan_av1_destroy(void *decoder) { }
int hk_vulkan_av1_push(void *decoder, const uint8_t *data, size_t length, int64_t pts, char *error, size_t size) {
    picture.timestamp = pts;
    return pending = 1;
}

#ifndef PACKED_ONLY
int hk_vulkan_av1_next_image(void *decoder, Frame *frame, void *image, char *error, size_t size) {
    if (!pending) return 0;
    *frame = picture;
    pending = 2;
    return 1;
}
int hk_vulkan_av1_download(void *decoder, Frame *frame, char *error, size_t size) {
    if (pending != 2) return -1;
    pending = 0;
    frame->y = pixels;
    frame->uv = pixels + 8;
    return 1;
}
#endif

int hk_vulkan_av1_next(void *decoder, Frame *frame, char *error, size_t size) {
    if (pending != 1) return 0;
    pending = 0;
    *frame = picture;
    frame->y = pixels;
    frame->uv = pixels + 8;
    return 1;
}
