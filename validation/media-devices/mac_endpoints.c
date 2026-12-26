#include <stdlib.h>
#include <string.h>

// Load the same dylib under all three names so the two discovery entry points
// can verify each other's call counts. No device or permission request is needed.
enum scenario { ok, audio_failure, capture_failure, input_only, changed, no_default, blank_uid, unknown_uid, blank_list };
static enum scenario failure;
static int combined, cameras, released, audio, camera_status, mic_status, defaults, opens;
static char opened[64];

int legacy(void) {
#ifdef LEGACY
    return 1;
#else
    return 0;
#endif
}

void configure(enum scenario scenario) {
    failure = scenario;
    combined = cameras = released = audio = camera_status = mic_status = 0;
    defaults = opens = 0;
    opened[0] = 0;
}

int complete(int endpoints_only) {
    int camera_only = endpoints_only && !legacy();
    return combined == 1 - camera_only && cameras == camera_only && released == 1 && audio == 1 &&
           defaults == (endpoints_only && !legacy() && failure != audio_failure && failure != input_only) && !opens &&
           camera_status == endpoints_only && mic_status == endpoints_only;
}

void hk_screen_mac(void) { abort(); }
void hk_capture_open(void) { abort(); }
int hk_capture_camera_authorization(void) { camera_status++; return 2; }
int hk_mac_audio_authorization(void) { mic_status++; return 1; }

#define CAMERA "{\"id\":\"mac-camera:c0\",\"name\":\"Camera\",\"kind\":\"camera\"}"
char *hk_capture_list(void) {
    combined++;
    return strdup(failure == capture_failure ? "invalid" :
        "[" CAMERA ",{\"id\":\"mac-screen:display:2\",\"name\":\"Display\",\"kind\":\"screen\"},"
        "{\"id\":\"mac-screen:desktop\",\"name\":\"Desktop\",\"kind\":\"screen\"},"
        "{\"id\":\"mac-screen:window:3\",\"name\":\"Window\",\"kind\":\"screen\"}]");
}
#ifndef LEGACY
char *hk_capture_list_cameras(void) {
    cameras++;
    return strdup(failure == capture_failure ? "invalid" : "[" CAMERA "]");
}
#endif
void hk_capture_free_string(char *data) { released++; free(data); }

int hk_mac_audio_list(void (*device)(const char *, const char *, int)) {
    audio++;
    if (failure == audio_failure) return -1;
    device("mac-audio-in:m0", "Mic", 0);
    if (failure == input_only) return 0;
    device(failure == blank_list ? "mac-audio-out: " : "mac-audio-out:s0", "Speaker", 1);
    if (failure == changed) device("mac-audio-out:s1", "Other", 1);
    return 0;
}

#ifndef LEGACY
int hk_mac_audio_default_output(void (*uid)(const char *)) {
    defaults++;
    if (failure == no_default) return -42;
    if (failure == blank_uid || failure == blank_list) uid(" ");
    else uid(failure == changed ? "s1" : failure == unknown_uid ? "m0" : "s0");
    return 0;
}
#endif

// Fail the open after recording its exact target. No PCM should be requested.
void *hk_mac_audio_open(const char *uid, int playback, void (*disconnect)(void), int (*cancelled)(void), int *status) {
    opens++;
    if (playback == 1 && !cancelled() && strlen(uid) < sizeof(opened)) strcpy(opened, uid);
    *status = -2;
    return NULL;
}

int playback_complete(const char *expected, int pinned) {
    return opens == (expected != NULL) && (!expected || !strcmp(opened, expected)) &&
           defaults == (!pinned && !legacy()) && (!pinned || !audio);
}
