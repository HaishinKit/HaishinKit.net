/* No capture APIs: produce one owned 2x2 NV12 frame, then remain silent. */
#include <stdint.h>
#include <stdlib.h>
#include <string.h>
int hk_capture_open(int mode, const char *id, int width, int height, int fps, void **handle) {
    (void)mode; (void)id; (void)width; (void)height; (void)fps;
    *handle = calloc(1, sizeof(int));
    return *handle ? 0 : -1;
}
int hk_capture_next(void *handle, uint8_t **data, int *width, int *height, int *full_range, int *bt709) {
    *data = NULL;
    if ((*(int *)handle)++) return 0;
    *data = malloc(6);
    if (!*data) return -1;
    memset(*data, 128, 6);
    *width = 2; *height = 2; *full_range = 0; *bt709 = 0;
    return 1;
}
void hk_capture_free_frame(void *data) { free(data); }
void hk_capture_close(void *handle) { free(handle); }
