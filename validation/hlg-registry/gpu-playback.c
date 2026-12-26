#include <stdint.h>
#include <stdlib.h>

// A partial bridge exposes constructors but cannot consume compressed input.
// Legacy bridges supply host output only. Hardware accepts AVC but lacks Metal.
#if !defined(HARDWARE) && !defined(NO_SURFACE) && !defined(NO_NEXT)
void *hk_vt_decoder_create(int hevc) { (void)hevc; return malloc(1); }
#endif
#ifndef LEGACY
void *hk_vt_decoder_create_hardware(int hevc) { return hevc ? NULL : calloc(1, sizeof(int64_t)); }
#ifdef NO_NEXT
// Metal works, but this decoder can only deliver hardware pictures to the host.
int hk_vt_surface_supported(void) { return 1; }
#else
void hk_vt_decoder_next_surface(void) { abort(); }
int hk_vt_surface_supported(void) { return 0; }
#endif
void hk_vt_surface_retain(void) { abort(); }
#ifndef NO_SURFACE
void hk_vt_surface_release(void) { abort(); }
#endif
void hk_vt_surface_read(void) { abort(); }
int hk_va_select_render_node(int node) { (void)node; abort(); }
#endif
void hk_vt_decoder_destroy(void *decoder) { free(decoder); }
#ifdef NO_NEXT
int hk_vt_decoder_push(int64_t *decoder, const uint8_t *data, int length, int64_t pts, int64_t dts) {
    (void)data; (void)length; (void)dts;
    *decoder = pts;
    return 0;
}
int hk_vt_decoder_next(int64_t *decoder, void **pixels, int *length, int *width, int *height,
                       int64_t *pts, int64_t *duration, int *full, int *bt709) {
    if (!*decoder) return 0;
    *pixels = calloc(6, 1);
    ((uint8_t *)*pixels)[0] = (uint8_t)(*decoder / 333333 + 1);
    *length = 6;
    *width = *height = 2;
    *pts = *decoder;
    *decoder = 0;
    *duration = 333333;
    *full = *bt709 = 0;
    return 1;
}
int hk_vt_decoder_drain(void *decoder) { (void)decoder; return 0; }
#else
void hk_vt_decoder_drain(void) { abort(); }
void hk_vt_decoder_next(void) { abort(); }
#ifndef PARTIAL
void hk_vt_decoder_push(void) { abort(); }
#endif
#endif
void hk_vt_free(void *pixels) { free(pixels); }
void *hk_va_decoder_create(int codec) { (void)codec; abort(); }
void hk_va_decoder_destroy(void *decoder) { (void)decoder; abort(); }
void hk_va_decoder_next(void) { abort(); }
void *hk_nvdec_create(int codec) { (void)codec; return NULL; }
void hk_nvdec_destroy(void *decoder) { (void)decoder; abort(); }
void hk_nvdec_next(void) { abort(); }
#ifndef PARTIAL
void hk_va_decoder_push(void) { abort(); }
void hk_nvdec_push(void) { abort(); }
#endif
