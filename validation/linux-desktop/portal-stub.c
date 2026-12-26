// No display or portal service required. At 30 fps send a single synthetic frame.
#define _DEFAULT_SOURCE
#include <stdio.h>
#include <string.h>
#include <unistd.h>
typedef int (*frame_fn)(const void *, int, int, int);
static int send_frame(frame_fn callback, int width) {
    unsigned char pixels[4 * 2 * 4] = {0};
    return callback(pixels, width, 2, width * 4);
}

#ifndef LEGACY
static int wait_for(frame_fn callback, int seconds) {
    for (int i = 0; i < seconds * 20; ++i) {
        if (!callback(NULL, 0, 0, 0)) return 0;
        usleep(50000);
    }
    return callback(NULL, 0, 0, 0);
}
#endif

// The frame rate selects a test scenario, so concurrent sessions stay independent.
static int capture(int rate, frame_fn callback, int width, char *error, int capacity) {
    if (rate == 30) { send_frame(callback, width); return 0; }
#ifndef LEGACY
    if (rate == 21) { // Selection takes longer than the first-frame limit.
        if (!wait_for(callback, 11)) return 0;
        snprintf(error, capacity, "Sharing declined.");
        return -1;
    }
    // ScreenCaptureKit can deliver the first sample before startCapture returns.
    if (rate == 22 && !send_frame(callback, width)) return 0;
    if (rate == 24 && !wait_for(callback, 1)) return 0; // One second in the picker.
    if (!callback(NULL, -1, 0, 0)) return 0;
    if (rate == 23 && !send_frame(callback, width)) return 0;
    // 22 and 23 are static after the first frame. 24 and 25 never produce a frame.
    wait_for(callback, 11);
    return 0;
#else
    (void)error; (void)capacity;
    return -1;
#endif
}
int hk_screen_capture(int portal, int rate, frame_fn callback, char *error, int capacity) {
    return portal == 1 ? capture(rate, callback, 2, error, capacity) : -1;
}
#ifdef LEGACY
int hk_portal_test_stub(void) { return 1; }
#else
int hk_portal_test_stub(void) { return 2; }
int hk_screen_capture_v2(int multiple, int rate, frame_fn callback, const char *restore,
                         void (*save)(const char *), char *error, int capacity) {
    const char *fresh = multiple ? "many" : "single";
    if (restore && (!save || strcmp(restore, fresh))) return -1;
    if (save) save(restore ? "renewed" : fresh);
    return capture(rate, callback, multiple ? 4 : 2, error, capacity);
}
#ifdef __APPLE__
int hk_screen_mac(int width, int height, int rate, frame_fn callback, char *error, int capacity) {
    if (width != 2 || height != 2) return -1;
    return capture(rate, callback, width, error, capacity);
}
int hk_screen_mac_source(int rate, frame_fn callback, char *error, int capacity) {
    return capture(rate, callback, 2, error, capacity);
}
#endif
#endif
