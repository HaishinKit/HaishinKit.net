// The stub accepts only complete samples and emits one synchronously, without a GPU.
#include <stdint.h>
#include <stdlib.h>

typedef struct { int length, ready; int64_t pts; } Decoder;
int hk_vt_decoder_av1_supported(void) { return 1; }
Decoder *hk_vt_decoder_create_av1(const uint8_t *config, int length, int w, int h, int matrix, int hlg) {
    if (length < 6 || w != 160 || h != 96 || config[4] != 0x0a || matrix != (hlg ? 9 : 2)) return NULL;
    Decoder *decoder = calloc(1, sizeof(*decoder));
    decoder->length = w * h * 3 / (hlg ? 1 : 2);
    return decoder;
}
void hk_vt_decoder_destroy(Decoder *decoder) { free(decoder); }
int hk_vt_decoder_push(Decoder *decoder, const uint8_t *data, int length, int64_t pts, int64_t dts) {
    if (!length || pts != dts + 1) return -1;
    // The test sends a split metadata OBU immediately before its second picture.
    if (pts == 200 && (length < 5 || data[0] != 0x2e || data[4] != 0x32)) return -1;
    decoder->ready = 1;
    decoder->pts = pts;
    return 0;
}
int hk_vt_decoder_drain(Decoder *decoder) { return decoder->ready ? -1 : 0; }
int hk_vt_decoder_next(Decoder *decoder, void **pixels, int *length, int *width, int *height,
        int64_t *pts, int64_t *duration, int *full, int *bt709) {
    if (!decoder->ready) return 0;
    *width = 160; *height = 96; *length = decoder->length;
    *pixels = calloc(*length, 1);
    *pts = decoder->pts; *duration = 400000; *full = *bt709 = 0;
    decoder->ready = 0;
    return 1;
}
void hk_vt_free(void *pixels) { free(pixels); }
