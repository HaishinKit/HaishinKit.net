// No display or portal service required. Each successful capture sends a single synthetic frame.
#include <string.h>
typedef int (*frame_fn)(const void *, int, int, int);
static int send_frame(frame_fn callback, int width) {
    unsigned char pixels[4 * 2 * 4] = {0};
    callback(pixels, width, 2, width * 4);
    return 0;
}
int hk_screen_capture(int portal, int rate, frame_fn callback, char *error, int capacity) {
    (void)error; (void)capacity;
    return portal == 1 && rate == 30 ? send_frame(callback, 2) : -1;
}
#ifdef LEGACY
int hk_portal_test_stub(void) { return 1; }
#else
int hk_portal_test_stub(void) { return 2; }
int hk_screen_capture_v2(int multiple, int rate, frame_fn callback, const char *restore,
                         void (*save)(const char *), char *error, int capacity) {
    (void)error; (void)capacity;
    const char *fresh = multiple ? "many" : "single";
    if (rate != 30 || (restore && (!save || strcmp(restore, fresh)))) return -1;
    if (save) save(restore ? "renewed" : fresh);
    return send_frame(callback, multiple ? 4 : 2);
}
#endif
