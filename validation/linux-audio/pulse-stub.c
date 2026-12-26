/* Minimal audio discovery and single-stream libpulse fixture. */
#include <pthread.h>
#include <stdatomic.h>
#include <stddef.h>
#include <stdint.h>
#include <string.h>

static pthread_t owner;
static _Atomic int lost, stall_after;
static int writes, released, valid, disconnected;
static int partial, bad_size, bad_write, pumped, offer, samples;
static int variable, drops, pending;

/* PipeWire mask: 1 source, 2 sink. A negative failure injects a late list error. */
static int nodes, failure, connections, sources, sinks, operations;
void configure_discovery(int mask, int fail) {
    nodes = mask;
    failure = fail;
    connections = sources = sinks = operations = 0;
}
int discovery_ok(void) {
    return sources == !(nodes & 1) && sinks == !(nodes & 2) &&
        connections == (nodes != 3) && (!connections || released) && !operations;
}
int hk_audio_list(void (*emit)(const char *, const char *, int)) {
    if (nodes & 1) emit("in", "Mic", 0);
    if (nodes & 2) emit("out", "Speaker", 1);
    return 1;
}

struct info { const char *name; uint32_t index; const char *description; };
typedef void (*callback)(void *, struct info *, int, void *);
void *pa_context_get_source_info_list(void *context, callback emit, void *user) {
    ++sources;
    if (failure == 1) return NULL;
    struct info mic = {"in", 1, "Mic"}, monitor = {"out.monitor", 2, "Monitor"};
    emit(context, &monitor, 0, user);
    emit(context, &mic, 0, user);
    emit(context, NULL, failure == -1 ? -1 : 1, user);
    ++operations;
    return context;
}
void *pa_context_get_sink_info_list(void *context, callback emit, void *user) {
    ++sinks;
    if (failure == 2) return NULL;
    struct info speaker = {"out", 3, "Speaker"};
    emit(context, &speaker, 0, user);
    emit(context, NULL, 1, user);
    ++operations;
    return context;
}
int pa_operation_get_state(void *op) { return 1; }
void pa_operation_cancel(void *op) {}
void pa_operation_unref(void *op) { --operations; }

void lose_endpoint(void) { lost = 1; }
void stall_after_writes(int count) { stall_after = count; }
int released_writes(void) { return released && valid ? writes : -1; }

void *pa_mainloop_new(void) {
    ++connections;
    owner = pthread_self();
    writes = released = disconnected = variable = 0;
    lost = 0;
    stall_after = -1;
    valid = 1;
    return &owner;
}
void *pa_mainloop_get_api(void *loop) { return loop; }
void *pa_context_new(void *api, const char *name) { return api; }
int pa_context_connect(void *context, const char *server, int flags, void *api) { return 0; }
int pa_context_get_state(void *context) { return disconnected ? 5 : 4; }
void *pa_stream_new(void *context, const char *name, void *spec, void *map) { return context; }
int pa_stream_connect_playback(void *stream, const char *name, void *attr, int flags, void *volume, void *sync) {
    partial = name && !strcmp(name, "partial");
    bad_size = name && !strcmp(name, "bad-size");
    bad_write = name && !strcmp(name, "bad-write");
    pumped = offer = samples = 0;
    return 0;
}
int pa_stream_connect_record(void *stream, const char *name, void *attr, int flags) {
    variable = name && !strcmp(name, "variable");
    drops = pending = 0;
    return 0;
}
int released_drops(void) { return released && valid && !pending ? drops : -1; }
int pa_stream_peek(void *stream, void **data, uintptr_t *bytes) {
    static int16_t block[8194];
    if (pending || !pumped) valid = 0;
    pending = 1;
    pumped = 0;
    int count = variable ? (drops == 4 ? 8194 : drops % 2 ? 2 : 1920) : 2;
    for (int i = 0; i < count; ++i) block[i] = variable ? drops + 1 : 0;
    *data = variable && drops % 4 == 3 ? NULL : block;
    *bytes = count * sizeof(int16_t);
    return 0;
}
int pa_stream_drop(void *stream) {
    if (!pending) valid = 0;
    pending = 0;
    ++drops;
    return 0;
}
int pa_stream_get_state(void *stream) { return 2; }

int pa_mainloop_iterate(void *loop, int block, int *result) {
    if (!pthread_equal(pthread_self(), owner) || block) valid = 0;
    pumped = 1;
    if (lost) disconnected = 1; /* Only pumping events reveals the loss. */
    *result = 0;
    return variable ? 1 : 0;
}
uintptr_t pa_stream_writable_size(void *stream) {
    if (!pumped) valid = 0;
    pumped = 0;
    if (bad_size) return UINTPTR_MAX;
    if (partial) {
        static const uintptr_t spaces[] = {3, 11, 0, 2, 7, UINTPTR_MAX - 1};
        if (offer == sizeof(spaces) / sizeof(*spaces)) return UINTPTR_MAX;
        return spaces[offer++];
    }
    if (stall_after < 0) return 8;
    return writes < stall_after ? 4 : 0;
}
int pa_stream_write(void *stream, int16_t *pcm, uintptr_t bytes, void *release, int64_t offset, int seek) {
    if (!pthread_equal(pthread_self(), owner) || release || offset || seek) valid = 0;
    if (partial) {
        // Only offers 2, 5 and 6 fit complete frames. The last write drains the block.
        if (!((offer == 2 && bytes == 8) || (offer == 5 && bytes == 4) || (offer == 6 && bytes == 8)))
            valid = 0;
        else for (uintptr_t i = 0; i < bytes / sizeof(*pcm); ++i)
            if (pcm[i] != ++samples) valid = 0;
    } else if (bytes != 4 || pcm[0] || pcm[1]) valid = 0;
    if (bad_write) return -1;
    ++writes;
    return 0;
}
int pa_stream_disconnect(void *stream) { return 0; }
void pa_stream_unref(void *stream) {}
void pa_context_disconnect(void *context) {}
void pa_context_unref(void *context) {}
void pa_mainloop_free(void *loop) { released = pthread_equal(pthread_self(), owner); }
