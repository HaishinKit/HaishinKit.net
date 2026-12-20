/* Test-only bridge: each process owns one live session and failed/dropped probes. */
#include <stdint.h>
#include <stdlib.h>
#include <string.h>

static int created;
int hk_vt_create_v2(int hevc, int width, int height, int fps, int bitrate, int gop, int profile, void **handle) {
    (void)hevc; (void)width; (void)height; (void)fps; (void)bitrate; (void)gop; (void)profile;
    int ordinal = ++created;
    *handle = NULL;
    if (ordinal > 1 && getenv("HK_VT_TEST_DROP_PROBE") == NULL) return -12908;
    int *session = malloc(sizeof(*session));
    if (!session) return -108;
    *session = ordinal;
    *handle = session;
    return 0;
}
void hk_vt_destroy(void *handle) { free(handle); }
int hk_vt_bitrate(void *handle, int bitrate) { (void)handle; (void)bitrate; return 0; }
int hk_vt_encode(void *handle, const uint8_t *input, int64_t pts, int64_t duration, int forceKey,
                 uint8_t **output, int *length, int *key) {
    (void)input; (void)pts; (void)duration; (void)forceKey;
    *output = NULL; *length = 0; *key = 0;
    if (*(int *)handle > 1) return 0;
    const uint8_t idr[] = { 0, 0, 0, 1, 0x65, 0x80 };
    *output = malloc(sizeof(idr));
    if (!*output) return -108;
    memcpy(*output, idr, sizeof(idr));
    *length = sizeof(idr); *key = 1;
    return 0;
}
void hk_vt_free(void *output) { free(output); }
