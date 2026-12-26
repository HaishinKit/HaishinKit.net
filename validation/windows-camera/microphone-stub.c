/* Single-worker 64-bit Media Foundation fixture. Exercise the real reader,
   native PCM copy, MFT input and multi-output loops without a microphone. */
#include <stdint.h>

#ifdef _WIN32
#define API __declspec(dllexport)
#else
#define API
#endif

typedef struct { void **slots; } object;
static int refs, locks, failed, convert, inputs, outputs, pending, shutdowns;
static int16_t pcm[8194], pushed[320];
static uint32_t length;
static int64_t timestamp, duration;

API void configure(int resample) {
    convert = resample;
    inputs = outputs = pending = shutdowns = failed = 0;
}
API int complete(void) { return !failed && !refs && !locks && shutdowns == 1 ? outputs : -1; }
static int acquire(object **out, object *value) { ++refs; *out = value; return 0; }
static uint32_t release(object *o) { --refs; return 0; }

API int CoInitializeEx(void *reserved, uint32_t mode) { return 0; }
API void CoUninitialize(void) {}
API int MFStartup(uint32_t version, uint32_t flags) { return 0; }
API int MFShutdown(void) { return 0; }
static int set_guid(object *o, void *key, void *value) { return 0; }
static int set_string(object *o, void *key, uint16_t *value) { return 0; }
static int set_uint(object *o, void *key, uint32_t value) { return 0; }
static int get_uint(object *o, uint32_t *key, uint32_t *value) {
    *value = *key == 0x5faeeae7 ? (convert ? 32000 : 48000) :
        *key == 0x37e48bf5 ? (convert ? 1 : 2) : (convert ? 2 : 4);
    return 0;
}
API int MFCreateMediaType(object **out) {
    static void *slots[] = {[2] = release, [7] = get_uint, [21] = set_uint, [24] = set_guid, [25] = set_string};
    static object type = {slots};
    return acquire(out, &type);
}
API int MFCreateAttributes(object **out, uint32_t count) { return MFCreateMediaType(out); }
static int shutdown_source(object *o) { ++shutdowns; return 0; }
API int MFCreateDeviceSource(object *attrs, object **out) {
    static void *slots[] = {[2] = release, [12] = shutdown_source};
    static object source = {slots};
    return acquire(out, &source);
}

static int lock(object *o, void **data, uint32_t *capacity, uint32_t *size) {
    ++locks;
    *data = size ? pcm : pushed;
    if (size) *size = length;
    return 0;
}
static int unlock(object *o) { --locks; return 0; }
static int set_length(object *o, uint32_t size) { if (size != length) failed = 1; return 0; }
API int MFCreateAlignedMemoryBuffer(uint32_t size, uint32_t mask, object **out) {
    static void *slots[] = {[2] = release, [3] = lock, [4] = unlock, [6] = set_length};
    static object buffer = {slots};
    if (size > sizeof(pushed)) return -1;
    return acquire(out, &buffer);
}
static int buffer(object *o, object **out) { return MFCreateAlignedMemoryBuffer(0, 0, out); }
static int add_buffer(object *o, object *in) { return 0; }
static int decode(object *o, void *key, uint64_t *time) { return -1; }
static int get_time(object *o, int64_t *time) { *time = inputs * 100000LL; return 0; }
static int set_time(object *o, int64_t time) { timestamp = time; return 0; }
static int set_duration(object *o, int64_t time) { duration = time; return 0; }
API int MFCreateSample(object **out) {
    static void *slots[] = {[2] = release, [8] = decode, [35] = get_time, [36] = set_time,
        [38] = set_duration, [41] = buffer, [42] = add_buffer};
    static object sample = {slots};
    return acquire(out, &sample);
}
static int output(object **out) {
    int count = outputs == 4 ? 8194 : outputs % 2 ? 2 : 1920;
    ++outputs;
    length = count * sizeof(int16_t);
    for (int i = 0; i < count; ++i) pcm[i] = outputs;
    return MFCreateSample(out);
}
static int get_type(object *o, uint32_t stream, object **out) { return MFCreateMediaType(out); }
static int set_type(object *o, uint32_t stream, void *reserved, object *type) { return 0; }
static int read_sample(object *o, uint32_t stream, uint32_t controls, uint32_t *actual,
        uint32_t *flags, int64_t *time, object **out) {
    *flags = 0;
    if (locks || pending || stream != 0xfffffffd) return -1;
    if (!convert) return output(out);
    int count = ++inputs % 2 ? 160 : 320;
    length = count * sizeof(int16_t);
    for (int i = 0; i < count; ++i) pcm[i] = -inputs;
    return MFCreateSample(out);
}
API int MFCreateSourceReaderFromMediaSource(object *source, object *attrs, object **out) {
    static void *slots[] = {[2] = release, [6] = get_type, [7] = set_type, [9] = read_sample};
    static object reader = {slots};
    return acquire(out, &reader);
}

static int format(object *o, uint32_t stream, object *type, uint32_t flags) { return 0; }
static int message(object *o, uint32_t code, uintptr_t param) { return 0; }
static int info(object *o, uint32_t stream, uint32_t *flags) { *flags = 0x100; return 0; }
static int push(object *o, uint32_t stream, object *sample, uint32_t flags) {
    if (timestamp != inputs * 100000LL || duration != (inputs % 2 ? 50000 : 100000)) failed = 1;
    for (int i = 0; i < length / sizeof(int16_t); ++i) if (pushed[i] != -inputs) failed = 1;
    pending = inputs % 2 ? 0 : 2; /* Buffer one input, then produce two packets. */
    return 0;
}
static int pull(object *o, uint32_t flags, uint32_t count, object **result, uint32_t *status) {
    if (!pending) return (int)0xc00d6d72;
    --pending;
    return output(result + 1);
}
API int CoCreateInstance(void *cls, void *outer, uint32_t ctx, void *iid, object **out) {
    static void *slots[] = {[2] = release, [7] = info, [15] = format, [16] = format,
        [23] = message, [24] = push, [25] = pull};
    static object transform = {slots};
    return acquire(out, &transform);
}
