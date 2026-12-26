// The partial capture bridge can report a refusal even though it cannot open a camera.
int hk_capture_camera_authorization(void) { return 2; }
int hk_vt_decoder_av1_supported(void) { return 0; }

#ifdef MISSING_FREE
// Calling any list would give EnumerationFailed instead of the expected missing export.
int hk_capture_open(void) { return -1; }
char *hk_capture_list_cameras(void) { return 0; }
char *hk_capture_list(void) { return 0; }
char *hk_capture_refresh_screens(void) { return 0; }
#endif

#ifdef COMPLETE_AV1_PROBE
// The probe only checks these names. Hardware is unavailable and no decoder is opened.
void hk_vt_decoder_create_av1(void) {}
void hk_vt_decoder_destroy(void) {}
void hk_vt_decoder_push(void) {}
void hk_vt_decoder_drain(void) {}
void hk_vt_decoder_next(void) {}
void hk_vt_free(void) {}
#endif
