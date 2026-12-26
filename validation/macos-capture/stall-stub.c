/* No capture APIs. Produce owned 2x2 NV12 frames, optionally stalling after the first. */
#include <stdint.h>
#include <stdlib.h>
#include <string.h>
int live_frames;
int live_handles;
int (*next_result)(void);
int window_opens;
int hk_capture_screen_authorized(void) { return 1; }
char *hk_capture_list(void) {
    return strdup("[{\"id\":\"mac-screen:window:21\",\"name\":\"Title\",\"kind\":\"screen\",\"ownerPid\":42},"
                  "{\"id\":\"mac-screen:window:22\",\"name\":\"Legacy\",\"kind\":\"screen\"}]");
}
char *hk_capture_refresh_screens(void) {
    return strdup("[{\"id\":\"mac-screen:window:21\",\"name\":\"Title\",\"kind\":\"screen\",\"ownerPid\":43}]");
}
void hk_capture_free_string(char *data) { free(data); }
int hk_capture_open(int mode, const char *id, int width, int height, int fps, void **handle) {
    (void)width; (void)height; (void)fps;
    if (strcmp(id, "synthetic-stall")) {
        // Require the original owner, even after rediscovery under a different PID.
        ++window_opens;
        *handle = NULL;
        if (strcmp(id, "window:21:42") || (mode != 1 && mode != 2)) return -4;
        return -3;
    }
    *handle = calloc(1, sizeof(int));
    if (!*handle) return -1;
    ++live_handles;
    return 0;
}
int hk_capture_next(void *handle, uint8_t **data, int *width, int *height, int *full_range, int *bt709) {
    *data = NULL;
    int result = next_result ? next_result() : (*(int *)handle)++ == 0;
    if (result != 1) return result;
    *data = malloc(6);
    if (!*data) return -1;
    ++live_frames;
    memset(*data, 128, 6);
    *width = 2; *height = 2; *full_range = 0; *bt709 = 0;
    return 1;
}
void hk_capture_free_frame(void *data) { --live_frames; free(data); }
void hk_capture_close(void *handle) { --live_handles; free(handle); }
