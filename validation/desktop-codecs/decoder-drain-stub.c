// No pictures. Input 1 fails finish and the next reset. Vulkan input 2 fails
// the push itself, before any attempt to drain.
#include <stdint.h>
#include <stdlib.h>
#include <stdio.h>

typedef struct { int fail, finished; } Decoder;
static int reject_reset;

static Decoder *create(void) {
    if (!reject_reset) return calloc(1, sizeof(Decoder));
    reject_reset = 0;
    return NULL;
}

static int finish(Decoder *d) {
    if (d->finished) return -1;
    d->finished = 1;
    reject_reset = d->fail;
    return d->fail ? -1 : 0;
}

Decoder *hk_vt_decoder_create(int hevc) { (void)hevc; return create(); }
void hk_vt_free(void *pixels) { free(pixels); }
void hk_vt_decoder_destroy(Decoder *d) { free(d); }
int hk_vt_decoder_push(Decoder *d, const uint8_t *data, int length, int64_t pts, int64_t dts) {
    (void)pts; (void)dts;
    if (!length || d->finished) return -1;
    d->fail = data[0];
    return 0;
}
int hk_vt_decoder_next(Decoder *d, void **pixels, int *length, int *width, int *height,
        int64_t *pts, int64_t *duration, int *full, int *bt709) {
    (void)d; (void)pixels; (void)length; (void)width; (void)height;
    (void)pts; (void)duration; (void)full; (void)bt709;
    return 0;
}
int hk_vt_decoder_drain(Decoder *d) { return finish(d); }

Decoder *hk_vt_file_create(void) { return create(); }
void hk_vt_file_free(Decoder *d) { free(d); }
int hk_vt_file_push(Decoder *d, const uint8_t *data, int length, int64_t pts, int64_t dts) {
    return hk_vt_decoder_push(d, data, length, pts, dts);
}
int hk_vt_file_read(Decoder *d, uint8_t *data, int capacity, int *w, int *h, int64_t *pts) {
    (void)d; (void)data; (void)capacity; (void)w; (void)h; (void)pts;
    return 0;
}
int hk_vt_file_drain(Decoder *d) { return finish(d); }
int hk_vt_file_reset(Decoder *d) {
    if (reject_reset) { reject_reset = 0; return -1; }
    *d = (Decoder){0};
    return 0;
}

Decoder *hk_vulkan_av1_create(char *error, size_t size) {
    Decoder *d = create();
    if (!d) snprintf(error, size, "reset failed");
    return d;
}
void hk_vulkan_av1_destroy(Decoder *d) { free(d); }
int hk_vulkan_av1_push(Decoder *d, const uint8_t *data, size_t length, int64_t pts, char *error, size_t size) {
    if (length && data[0] != 2 && !hk_vt_decoder_push(d, data, (int)length, pts, pts)) return 0;
    snprintf(error, size, "push failed");
    return -1;
}
int hk_vulkan_av1_next(Decoder *d, void *frame, char *error, size_t size) {
    (void)frame; (void)error; (void)size;
    return d->finished ? 2 : 0;
}
static void (*cancel)(void);
void test_cancel_on_finish(void (*callback)(void)) { cancel = callback; }
int hk_vulkan_av1_finish(Decoder *d, char *error, size_t size) {
    if (cancel) { cancel(); cancel = NULL; }
    if (!finish(d)) return 0;
    snprintf(error, size, "finish failed");
    return -1;
}
