#include <pipewire/pipewire.h>
#include <spa/param/audio/format-utils.h>
#include <pthread.h>

typedef void (*device_fn)(const char *name, const char *label, int playback);
typedef void (*disconnect_fn)(void);
typedef int (*cancelled_fn)(void);

enum { FRAME_BYTES = 4, CAPACITY = 4800 }; // 100 ms of interleaved stereo S16
struct audio {
    struct pw_thread_loop *loop;
    struct pw_context *context;
    struct pw_core *core;
    struct pw_registry *registry;
    struct pw_stream *stream;
    struct spa_hook core_hook, registry_hook, stream_hook;
    device_fn enumerate;
    disconnect_fn disconnect;
    const char *name; // borrowed only during the initial registry sync
    uint32_t target_id;
    char serial[32];
    int seq;
    bool synced, playback, ready, stopped;
    uint32_t first, count;
    uint8_t pcm[CAPACITY * FRAME_BYTES];
};

static void init(void) { pw_init(NULL, NULL); }

// All events (including process, without RT_PROCESS) run under the thread-loop lock.
// Never wait for managed PCM producers/consumers from PipeWire callbacks.
static void fail(struct audio *a)
{
    if (a->stopped) return;
    a->stopped = true;
    pw_thread_loop_signal(a->loop, false);
    if (a->disconnect) a->disconnect();
}

static void on_error(void *data, uint32_t id, int seq, int res, const char *message)
{
    (void)seq; (void)message;
    if (id == PW_ID_CORE || res == -EPIPE) fail(data);
}

static void on_done(void *data, uint32_t id, int seq)
{
    struct audio *a = data;
    if (id == PW_ID_CORE && seq == a->seq) {
        a->synced = true;
        pw_thread_loop_signal(a->loop, false);
    }
}

static void on_global(void *data, uint32_t id, uint32_t permissions,
                      const char *type, uint32_t version, const struct spa_dict *props)
{
    (void)permissions; (void)version;
    struct audio *a = data;
    if (a->synced || !props || strcmp(type, PW_TYPE_INTERFACE_Node)) return;
    const char *kind = spa_dict_lookup(props, PW_KEY_MEDIA_CLASS);
    const char *name = spa_dict_lookup(props, PW_KEY_NODE_NAME);
    if (!kind || !name || !*name || !strcmp(name, "auto") || !strcmp(name, "0")) return;
    bool output = !strcmp(kind, "Audio/Sink") || !strcmp(kind, "Audio/Sink/Virtual");
    if (!output && strcmp(kind, "Audio/Source") && strcmp(kind, "Audio/Source/Virtual")) return;
    if (a->enumerate) {
        const char *label = spa_dict_lookup(props, PW_KEY_NODE_DESCRIPTION);
        if (!label) label = spa_dict_lookup(props, PW_KEY_NODE_NICK);
        a->enumerate(name, label ? label : name, output);
    } else if (a->name && output == a->playback && !strcmp(name, a->name)) {
        // Pin this instance even if another device reuses its name or global id.
        const char *serial = spa_dict_lookup(props, PW_KEY_OBJECT_SERIAL);
        if (serial && strlen(serial) < sizeof(a->serial)) {
            strcpy(a->serial, serial);
            a->target_id = id;
        }
    }
}

static void on_remove(void *data, uint32_t id)
{
    struct audio *a = data;
    if (id == a->target_id) fail(a);
}

static void on_state(void *data, enum pw_stream_state old, enum pw_stream_state state, const char *error)
{
    (void)old; (void)error;
    struct audio *a = data;
    if (state == PW_STREAM_STATE_ERROR || state == PW_STREAM_STATE_UNCONNECTED) fail(a);
    if (state == PW_STREAM_STATE_STREAMING) {
        a->ready = true;
        pw_thread_loop_signal(a->loop, false);
    }
}

// Move up to 'frames' between a contiguous buffer and the bounded queue.
static uint32_t move_pcm(struct audio *a, uint8_t *pcm, uint32_t frames, bool enqueue)
{
    uint32_t n = SPA_MIN(frames, enqueue ? CAPACITY - a->count : a->count);
    uint32_t pos = enqueue ? (a->first + a->count) % CAPACITY : a->first;
    uint32_t first = SPA_MIN(n, CAPACITY - pos) * FRAME_BYTES;
    uint32_t rest = n * FRAME_BYTES - first;
    if (enqueue) {
        memcpy(a->pcm + pos * FRAME_BYTES, pcm, first);
        memcpy(a->pcm, pcm + first, rest);
        a->count += n;
    } else {
        memcpy(pcm, a->pcm + pos * FRAME_BYTES, first);
        memcpy(pcm + first, a->pcm, rest);
        a->first = (pos + n) % CAPACITY;
        a->count -= n;
    }
    return n;
}

static void capture_pcm(struct audio *a, const struct spa_data *d)
{
    if (!d->maxsize) return;
    uint32_t total = SPA_MIN(d->chunk->size, d->maxsize) / FRAME_BYTES;
    uint32_t frames = SPA_MIN(total, (uint32_t)CAPACITY);
    if (!frames) return;
    // Drop the oldest frames on overrun. SPA offsets can wrap even within a sample.
    if (a->count + frames > CAPACITY) {
        a->first = (a->first + a->count + frames) % CAPACITY;
        a->count = CAPACITY - frames;
    }
    uint32_t offset = ((uint64_t)d->chunk->offset + (total - frames) * FRAME_BYTES) % d->maxsize;
    uint32_t bytes = frames * FRAME_BYTES;
    uint8_t *src = (uint8_t *)d->data + offset;
    if (bytes <= d->maxsize - offset && !(d->chunk->flags & SPA_CHUNK_FLAG_EMPTY)) {
        move_pcm(a, src, frames, true);
        return;
    }
    uint8_t block[CAPACITY * FRAME_BYTES];
    if (d->chunk->flags & SPA_CHUNK_FLAG_EMPTY) {
        memset(block, 0, bytes);
    } else {
        uint32_t first = d->maxsize - offset;
        memcpy(block, src, first);
        memcpy(block + first, d->data, bytes - first);
    }
    move_pcm(a, block, frames, true);
}

static void on_process(void *data)
{
    struct audio *a = data;
    struct pw_buffer *buffer = pw_stream_dequeue_buffer(a->stream);
    if (!buffer) return;
    struct spa_buffer *b = buffer->buffer;
    struct spa_data *d = b->n_datas ? &b->datas[0] : NULL;
    if (!d || !d->data || !d->chunk) {
        fail(a);
    } else if (a->playback) {
        uint32_t frames = d->maxsize / FRAME_BYTES;
        if (buffer->requested && buffer->requested < frames) frames = buffer->requested;
        uint32_t n = move_pcm(a, d->data, frames, false);
        memset((uint8_t *)d->data + n * FRAME_BYTES, 0, (frames - n) * FRAME_BYTES);
        d->chunk->offset = 0;
        d->chunk->size = frames * FRAME_BYTES;
        d->chunk->stride = FRAME_BYTES;
        d->chunk->flags = 0;
        buffer->size = frames;
    } else {
        capture_pcm(a, d);
    }
    pw_stream_queue_buffer(a->stream, buffer);
    pw_thread_loop_signal(a->loop, false);
}

void hk_audio_close(struct audio *a)
{
    if (!a) return;
    if (a->loop) pw_thread_loop_stop(a->loop);
    a->stopped = true;
    if (a->stream) pw_stream_destroy(a->stream);
    if (a->registry) pw_proxy_destroy((struct pw_proxy *)a->registry);
    if (a->core) pw_core_disconnect(a->core);
    if (a->context) pw_context_destroy(a->context);
    if (a->loop) pw_thread_loop_destroy(a->loop);
    free(a);
}

static bool wait_for(struct audio *a, const bool *flag, cancelled_fn cancelled)
{
    struct timespec deadline;
    pw_thread_loop_get_time(a->loop, &deadline, 3 * SPA_NSEC_PER_SEC);
    while (!a->stopped && !*flag) {
        // The caller cannot signal this stream until open returns. Check its
        // token on the opening thread without extending the setup deadline.
        struct timespec until = deadline;
        bool final_wait = true;
        if (cancelled) {
            if (cancelled()) return false;
            pw_thread_loop_get_time(a->loop, &until, 25 * SPA_NSEC_PER_MSEC);
            final_wait = until.tv_sec > deadline.tv_sec ||
                         (until.tv_sec == deadline.tv_sec && until.tv_nsec >= deadline.tv_nsec);
            if (final_wait) until = deadline;
        }
        int result = pw_thread_loop_timed_wait_full(a->loop, &until);
        if (result < 0 && (final_wait || result != -ETIMEDOUT)) return false;
    }
    return !a->stopped;
}

static bool connect_stream(struct audio *a, cancelled_fn cancelled)
{
    static const struct pw_stream_events events = {
        .version = PW_VERSION_STREAM_EVENTS, .state_changed = on_state, .process = on_process
    };
    // Only an explicitly requested default output is left to the session manager.
    bool use_default = a->playback && !a->name;
    if (!use_default && !a->serial[0]) return false;
    struct pw_properties *props = pw_properties_new(
        PW_KEY_MEDIA_TYPE, "Audio", PW_KEY_MEDIA_CATEGORY, a->playback ? "Playback" : "Capture",
        PW_KEY_NODE_LATENCY, "960/48000", PW_KEY_NODE_DONT_RECONNECT, "true", NULL);
    if (!props) return false;
    if (!use_default && (pw_properties_set(props, PW_KEY_TARGET_OBJECT, a->serial) < 0 ||
                         pw_properties_set(props, "node.dont-fallback", "true") < 0)) {
        pw_properties_free(props);
        return false;
    }
    a->stream = pw_stream_new(a->core, "HaishinKit", props);
    if (!a->stream) return false;
    pw_stream_add_listener(a->stream, &a->stream_hook, &events, a);
    uint8_t bytes[1024];
    struct spa_pod_builder builder = SPA_POD_BUILDER_INIT(bytes, sizeof(bytes));
    struct spa_audio_info_raw format = {
        .format = SPA_AUDIO_FORMAT_S16, .rate = 48000, .channels = 2,
        .position = { SPA_AUDIO_CHANNEL_FL, SPA_AUDIO_CHANNEL_FR }
    };
    const struct spa_pod *param = spa_format_audio_raw_build(&builder, SPA_PARAM_EnumFormat, &format);
    return pw_stream_connect(a->stream, a->playback ? PW_DIRECTION_OUTPUT : PW_DIRECTION_INPUT,
        PW_ID_ANY, PW_STREAM_FLAG_AUTOCONNECT | PW_STREAM_FLAG_MAP_BUFFERS | PW_STREAM_FLAG_DONT_RECONNECT,
        &param, 1) >= 0 && wait_for(a, &a->ready, cancelled);
}

static struct audio *open_audio(device_fn enumerate, const char *name, int playback, disconnect_fn disconnect, cancelled_fn cancelled)
{
    static pthread_once_t once = PTHREAD_ONCE_INIT;
    static const struct pw_core_events core_events = {
        .version = PW_VERSION_CORE_EVENTS, .done = on_done, .error = on_error
    };
    static const struct pw_registry_events registry_events = {
        .version = PW_VERSION_REGISTRY_EVENTS, .global = on_global, .global_remove = on_remove
    };
    pthread_once(&once, init);
    struct audio *a = calloc(1, sizeof(*a));
    if (!a) return NULL;
    a->enumerate = enumerate;
    a->name = name;
    a->playback = playback;
    a->target_id = PW_ID_ANY;
    a->loop = pw_thread_loop_new("hk-audio", NULL);
    if (!a->loop) goto failed;
    a->context = pw_context_new(pw_thread_loop_get_loop(a->loop), NULL, 0);
    if (!a->context) goto failed;
    a->core = pw_context_connect(a->context, NULL, 0);
    if (!a->core) goto failed;
    pw_core_add_listener(a->core, &a->core_hook, &core_events, a);
    a->registry = pw_core_get_registry(a->core, PW_VERSION_REGISTRY, 0);
    if (!a->registry) goto failed;
    pw_registry_add_listener(a->registry, &a->registry_hook, &registry_events, a);
    a->seq = pw_core_sync(a->core, PW_ID_CORE, 0);
    if (a->seq < 0 || pw_thread_loop_start(a->loop) < 0) goto failed;
    pw_thread_loop_lock(a->loop);
    bool ok = wait_for(a, &a->synced, cancelled) && (enumerate || (!cancelled() && connect_stream(a, cancelled)));
    a->name = NULL;
    a->disconnect = disconnect;
    pw_thread_loop_unlock(a->loop);
    if (ok) return a;
failed:
    hk_audio_close(a);
    return NULL;
}

int hk_audio_list(device_fn enumerate)
{
    struct audio *a = open_audio(enumerate, NULL, 0, NULL, NULL);
    if (!a) return 0;
    hk_audio_close(a);
    return 1;
}

struct audio *hk_audio_open_cancellable(const char *name, int playback, disconnect_fn disconnect, cancelled_fn cancelled)
{
    return open_audio(NULL, name, playback, disconnect, cancelled);
}

void hk_audio_stop(struct audio *a)
{
    pw_thread_loop_lock(a->loop);
    a->stopped = true;
    pw_thread_loop_signal(a->loop, false);
    pw_thread_loop_unlock(a->loop);
}

static int transfer(struct audio *a, uint8_t *pcm, int frames, int timeout_ms)
{
    int result = 0;
    pw_thread_loop_lock(a->loop);
    while (frames > 0 && !a->stopped) {
        uint32_t n = move_pcm(a, pcm, frames, a->playback);
        if (!n && timeout_ms > 0) {
            // Reuse the same deadline across signals until the queue actually drains.
            struct timespec deadline;
            pw_thread_loop_get_time(a->loop, &deadline, (int64_t)timeout_ms * SPA_NSEC_PER_MSEC);
            while (!a->stopped && a->count == CAPACITY) {
                int error = pw_thread_loop_timed_wait_full(a->loop, &deadline);
                if (error < 0 && !a->stopped && a->count == CAPACITY) {
                    result = error == -ETIMEDOUT ? -2 : -1;
                    break;
                }
            }
            if (result) break;
        } else if (!n) {
            pw_thread_loop_wait(a->loop);
        }
        frames -= n;
        pcm += n * FRAME_BYTES;
    }
    pw_thread_loop_unlock(a->loop);
    return frames == 0 ? 1 : result;
}

int hk_audio_transfer(struct audio *a, uint8_t *pcm, int frames)
{
    return transfer(a, pcm, frames, 0);
}

// 1 complete, 0 stopped, -2 output stalled, -1 other failure.
int hk_audio_write(struct audio *a, uint8_t *pcm, int frames, int timeout_ms)
{
    if (!a->playback || timeout_ms <= 0) return -1;
    return transfer(a, pcm, frames, timeout_ms);
}
