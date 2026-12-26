#include <libportal/portal.h>
#include <pipewire/pipewire.h>
#include <spa/param/video/format-utils.h>
#include <xcb/xcb.h>
#include <xcb/xcbext.h>
#ifdef HK_X11_RANDR
#include <xcb/randr.h>
#endif
#include <poll.h>
#include <cstdlib>
#include <cstring>
#include <algorithm>
#include <chrono>
#include <thread>
#include <mutex>
#include <cerrno>
#include "monitor_canvas.h"

namespace {
using Callback = int (*)(const void*, int, int, int);
using DisplayFound = void (*)(const char*, int, int, int);
using Clock = std::chrono::steady_clock;

struct Capture {
    Callback callback;
    char* error;
    int capacity;
    bool stopped = false;

    bool running() { return !stopped && callback(nullptr, 0, 0, 0); }
    int fail(const char* message) {
        stopped = true;
        g_strlcpy(error, message, capacity);
        return -1;
    }

    template<class Reply>
    Reply* wait_reply(xcb_connection_t* display, unsigned sequence) {
        if (xcb_flush(display) <= 0) return nullptr;
        pollfd socket{xcb_get_file_descriptor(display), POLLIN, 0};
        while (running() && !xcb_connection_has_error(display)) {
            void* reply = nullptr;
            xcb_generic_error_t* problem = nullptr;
            if (xcb_poll_for_reply(display, sequence, &reply, &problem)) {
                std::free(problem);
                return static_cast<Reply*>(reply);
            }
            if (poll(&socket, 1, 20) < 0 && errno != EINTR) return nullptr;
        }
        return nullptr;
    }

#ifdef HK_X11_RANDR
    // Resolve the selected logical monitor on the same connection as GetImage.
    // Never substitute the root desktop for an unavailable selection.
    bool monitors(xcb_connection_t* display, xcb_window_t root, xcb_atom_t selected,
                  xcb_randr_monitor_info_t& rect, DisplayFound found = nullptr) {
        auto* reply = wait_reply<xcb_randr_get_monitors_reply_t>(display,
            xcb_randr_get_monitors(display, root, 1).sequence);
        if (!reply) return false;
        bool matched = false;
        for (auto it = xcb_randr_get_monitors_monitors_iterator(reply); it.rem; xcb_randr_monitor_info_next(&it)) {
            const auto& item = *it.data;
            if (!item.name || item.x < 0 || item.y < 0 || item.width < 2 || item.height < 2) continue;
            if (found) {
                auto* name = wait_reply<xcb_get_atom_name_reply_t>(display, xcb_get_atom_name(display, item.name).sequence);
                if (!name) { std::free(reply); return false; }
                if (name->name_len > 0) found(xcb_get_atom_name_name(name), name->name_len, item.width, item.height);
                std::free(name);
            } else if (item.name == selected) {
                rect = item;
                matched = true;
                break;
            }
        }
        std::free(reply);
        return found || matched;
    }
#endif

    int x11(xcb_connection_t* display, int index, int rate, const char* name = nullptr, DisplayFound found = nullptr) {
#ifndef HK_X11_RANDR
        if (name || found) return fail("Rebuild with xcb-randr to capture a single monitor.");
#endif
        if (!display || xcb_connection_has_error(display)) return fail("Cannot open X11 display.");
        auto* setup = xcb_get_setup(display);
        auto screens = xcb_setup_roots_iterator(setup);
        while (screens.rem && index-- > 0) xcb_screen_next(&screens);
        if (!screens.rem) return fail("Missing X11 screen.");
        const auto& root = *screens.data;
        bool packed = false, bgr = false;
        for (auto it = xcb_setup_pixmap_formats_iterator(setup); it.rem; xcb_format_next(&it))
            if (it.data->depth == root.root_depth && it.data->bits_per_pixel == 32) packed = true;
        for (auto depth = xcb_screen_allowed_depths_iterator(&root); depth.rem; xcb_depth_next(&depth))
            for (auto v = xcb_depth_visuals_iterator(depth.data); v.rem; xcb_visualtype_next(&v))
                if (v.data->visual_id == root.root_visual && v.data->red_mask == 0xff0000 &&
                    v.data->green_mask == 0xff00 && v.data->blue_mask == 0xff) bgr = true;
        if (!packed || !bgr || setup->image_byte_order != XCB_IMAGE_ORDER_LSB_FIRST)
            return fail("X11 capture requires a 32-bit BGRx visual.");
#ifdef HK_X11_RANDR
        xcb_atom_t selected = XCB_NONE;
        xcb_randr_monitor_info_t monitor{};
        if (found) return monitors(display, root.root, selected, monitor, found) ? 0 : -1;
        if (name) {
            size_t length = std::strlen(name);
            if (length == 0 || length > UINT16_MAX) return fail("Invalid X11 monitor name.");
            auto* atom = wait_reply<xcb_intern_atom_reply_t>(display, xcb_intern_atom(display, 1, length, name).sequence);
            if (atom) { selected = atom->atom; std::free(atom); }
            if (!selected) return fail("Unknown X11 monitor.");
        }
#endif
        while (running()) {
            auto next = Clock::now() + std::chrono::nanoseconds(1000000000 / rate);
            // Checked XCB replies confine disconnects and resize errors to this session.
            int x = 0, y = 0, w, h;
#ifdef HK_X11_RANDR
            if (selected) {
                if (!monitors(display, root.root, selected, monitor)) return fail("X11 monitor disconnected.");
                x = monitor.x; y = monitor.y; w = monitor.width; h = monitor.height;
            } else
#endif
            {
                auto geometry = wait_reply<xcb_get_geometry_reply_t>(display, xcb_get_geometry(display, root.root).sequence);
                if (!geometry) return fail("Cannot query the X11 root window.");
                w = geometry->width; h = geometry->height;
                std::free(geometry);
            }
            if (w < 2 || h < 2 || int64_t(w) * h > INT32_MAX / 4) return fail("Invalid X11 geometry.");
            auto request = xcb_get_image(display, XCB_IMAGE_FORMAT_Z_PIXMAP, root.root, x, y, w, h, UINT32_MAX);
            auto* image = wait_reply<xcb_get_image_reply_t>(display, request.sequence);
            if (!image) return fail("X11 capture failed during resize or disconnect.");
            if (image->depth != root.root_depth || xcb_get_image_data_length(image) != w * h * 4)
                fail("Unexpected X11 frame layout.");
#ifdef HK_X11_RANDR
            // Discard a frame if GetImage raced a layout change.
            else if (selected && !monitors(display, root.root, selected, monitor))
                fail("X11 monitor disconnected.");
            else if (!selected || (monitor.x == x && monitor.y == y && monitor.width == w && monitor.height == h))
#else
            else
#endif
                stopped = !callback(xcb_get_image_data(image), w, h, w * 4);
            std::free(image);
            while (running() && Clock::now() < next)
                std::this_thread::sleep_until(std::min(next, Clock::now() + std::chrono::milliseconds(20)));
        }
        return *error ? -1 : 0;
    }
};

struct Portal {
    Capture& capture;
    GMainContext* context = g_main_context_new();
    GCancellable* cancel = g_cancellable_new();
    GError* error = nullptr;
    XdpPortal* portal = nullptr;
    XdpSession* session = nullptr;
    GAsyncResult* reply = nullptr;
    pw_loop* loop = nullptr;
    pw_context* client = nullptr;
    pw_core* core = nullptr;
    struct Input {
        Portal* owner;
        int index;
        uint32_t node;
        pw_stream* stream;
        spa_hook listener;
        spa_video_info_raw video;
    };
    std::array<Input, hk::MonitorCanvas::maxSources> inputs{};
    pw_stream_events events{};
    hk::MonitorCanvas canvas;
    bool combine = false;

    explicit Portal(Capture& owner) : capture(owner) { g_main_context_push_thread_default(context); }
    ~Portal() {
        for (auto& input : inputs) {
            if (!input.stream) continue;
            spa_hook_remove(&input.listener);
            pw_stream_destroy(input.stream);
        }
        if (core) pw_core_disconnect(core);
        if (client) pw_context_destroy(client);
        if (loop) {
            pw_loop_leave(loop);
            pw_loop_destroy(loop);
        }
        if (session) {
            if (xdp_session_get_session_state(session) != XDP_SESSION_CLOSED) xdp_session_close(session);
            g_object_unref(session);
        }
        if (portal) g_object_unref(portal);
        g_clear_object(&reply);
        g_clear_error(&error);
        g_object_unref(cancel);
        g_main_context_pop_thread_default(context);
        g_main_context_unref(context);
    }

    static void complete(GObject*, GAsyncResult* result, gpointer data) {
        static_cast<Portal*>(data)->reply = G_ASYNC_RESULT(g_object_ref(result));
    }
    void await_reply() {
        // Drain the callback even on cancellation so its user data stays alive.
        while (!reply) {
            if (!capture.running()) g_cancellable_cancel(cancel);
            if (!g_main_context_iteration(context, false)) g_usleep(10000);
        }
    }

    static void process(void* data) {
        auto& input = *static_cast<Input*>(data);
        auto& self = *input.owner;
        auto* buffer = pw_stream_dequeue_buffer(input.stream);
        if (!buffer) return;
        auto* frame = buffer->buffer;
        auto size = input.video.size;
        if (frame->n_datas && size.width && size.height && self.capture.running()) {
            auto& plane = frame->datas[0];
            auto* chunk = plane.chunk;
            if (!plane.data || !chunk) self.capture.fail("PipeWire frame is not CPU accessible.");
            else if (chunk->size && !(chunk->flags & SPA_CHUNK_FLAG_CORRUPTED)) {
                auto row = uint64_t(size.width) * 4;
                auto stride = chunk->stride;
                if (stride <= 0 || uint64_t(stride) < row || chunk->offset > plane.maxsize ||
                    uint64_t(size.height - 1) * stride + row > std::min(chunk->size, plane.maxsize - chunk->offset))
                    self.capture.fail("Invalid PipeWire video plane.");
                else {
                    auto* pixels = static_cast<uint8_t*>(plane.data) + chunk->offset;
                    if (self.combine) {
                        if (!self.canvas.update(input.index, pixels, size.width, size.height, stride))
                            self.capture.fail("Invalid or oversized monitor frame.");
                    } else if (!self.capture.callback(pixels, size.width, size.height, stride))
                        self.capture.stopped = true;
                }
            }
        }
        pw_stream_queue_buffer(input.stream, buffer);
    }

    int read(bool multiple, int rate, const char* restore, void (*onToken)(const char*)) {
        if (!capture.running()) return 0;
        portal = xdp_portal_initable_new(&error);
        if (!portal) return capture.fail(error ? error->message : "No desktop portal.");
        auto outputs = multiple ? XDP_OUTPUT_MONITOR : XdpOutputType(XDP_OUTPUT_MONITOR | XDP_OUTPUT_WINDOW);
        auto flags = multiple ? XDP_SCREENCAST_FLAG_MULTIPLE : XDP_SCREENCAST_FLAG_NONE;
        xdp_portal_create_screencast_session(portal, outputs, flags, XDP_CURSOR_MODE_EMBEDDED,
            onToken ? XDP_PERSIST_MODE_PERSISTENT : XDP_PERSIST_MODE_NONE, restore, cancel, complete, this);
        await_reply();
        session = xdp_portal_create_screencast_session_finish(portal, reply, &error);
        g_clear_object(&reply);
        if (!session) return capture.fail(error ? error->message : "Cannot create a ScreenCast session.");
        if (!capture.running()) return 0;
        xdp_session_start(session, nullptr, cancel, complete, this);
        await_reply();
        if (!xdp_session_start_finish(session, reply, &error))
            return capture.fail(error ? error->message : "Screen sharing was declined.");
        if (!capture.running()) return 0;
        auto* streams = xdp_session_get_streams(session);
        auto count = streams ? g_variant_n_children(streams) : 0;
        if (!count || count > (multiple ? hk::MonitorCanvas::maxSources : 1))
            return capture.fail("Invalid portal stream count (maximum 8 monitors).");
        combine = multiple;
        canvas.count = int(count);
        for (int i = 0; i < canvas.count; ++i) {
            auto& input = inputs[i];
            input.owner = this;
            input.index = i;
            GVariant* properties;
            g_variant_get_child(streams, i, "(u@a{sv})", &input.node, &properties);
            auto& tile = canvas.tiles[i];
            tile.positioned = g_variant_lookup(properties, "position", "(ii)", &tile.x, &tile.y);
            g_variant_lookup(properties, "size", "(ii)", &tile.logicalWidth, &tile.logicalHeight);
            uint32_t type = XDP_OUTPUT_MONITOR;
            g_variant_lookup(properties, "source_type", "u", &type);
            g_variant_unref(properties);
            if (input.node == PW_ID_ANY || (multiple && type != XDP_OUTPUT_MONITOR))
                return capture.fail("Invalid portal stream.");
            for (int j = 0; j < i; ++j)
                if (inputs[j].node == input.node) return capture.fail("Duplicate portal stream.");
        }
        if (onToken) {
            auto* token = xdp_session_get_restore_token(session);
            if (token && *token) onToken(token);
            g_free(token);
            if (!capture.running()) return 0;
        }

        static std::once_flag initialized;
        std::call_once(initialized, [] { pw_init(nullptr, nullptr); });
        loop = pw_loop_new(nullptr);
        if (!loop) return capture.fail("Cannot create PipeWire loop.");
        pw_loop_enter(loop);
        client = pw_context_new(loop, nullptr, 0);
        if (!client) return capture.fail("Cannot create PipeWire context.");
        int fd = xdp_session_open_pipewire_remote(session);
        if (fd < 0) return capture.fail("Cannot open portal PipeWire remote.");
        core = pw_context_connect_fd(client, fd, nullptr, 0);
        if (!core) return capture.fail("Cannot connect to portal PipeWire remote.");
        events.version = PW_VERSION_STREAM_EVENTS;
        events.process = process;
        events.state_changed = [](void* data, pw_stream_state, pw_stream_state state, const char* reason) {
            if (state == PW_STREAM_STATE_ERROR || state == PW_STREAM_STATE_UNCONNECTED)
                static_cast<Input*>(data)->owner->capture.fail(reason ? reason : "PipeWire disconnected.");
        };
        events.param_changed = [](void* data, uint32_t id, const spa_pod* param) {
            if (id != SPA_PARAM_Format) return;
            auto& self = *static_cast<Input*>(data);
            self.video = {};
            if (param && spa_format_video_raw_parse(param, &self.video) < 0)
                self.owner->capture.fail("Invalid PipeWire video format.");
        };
        uint8_t storage[1024];
        spa_pod_builder builder = SPA_POD_BUILDER_INIT(storage, sizeof storage);
        const auto* format = static_cast<spa_pod*>(spa_pod_builder_add_object(&builder,
            SPA_TYPE_OBJECT_Format, SPA_PARAM_EnumFormat,
            SPA_FORMAT_mediaType, SPA_POD_Id(SPA_MEDIA_TYPE_video),
            SPA_FORMAT_mediaSubtype, SPA_POD_Id(SPA_MEDIA_SUBTYPE_raw),
            SPA_FORMAT_VIDEO_format, SPA_POD_CHOICE_ENUM_Id(3, SPA_VIDEO_FORMAT_BGRx,
                SPA_VIDEO_FORMAT_BGRx, SPA_VIDEO_FORMAT_BGRA)));
        // Keep process callbacks on this worker's loop, never the realtime thread.
        for (int i = 0; i < canvas.count; ++i) {
            if (!capture.running()) return capture.stopped ? -1 : 0;
            auto& input = inputs[i];
            input.stream = pw_stream_new(core, "HaishinKit ScreenCast", nullptr);
            if (!input.stream) return capture.fail("Cannot create PipeWire stream.");
            pw_stream_add_listener(input.stream, &input.listener, &events, &input);
            if (pw_stream_connect(input.stream, PW_DIRECTION_INPUT, input.node,
                pw_stream_flags(PW_STREAM_FLAG_AUTOCONNECT | PW_STREAM_FLAG_MAP_BUFFERS), &format, 1) < 0)
                return capture.fail("Cannot connect to the selected screen.");
        }
        // Arm DesktopCapture's first-frame wait only after the picker and all
        // stream connections. Older clients treat any null frame as a poll.
        if (capture.stopped) return -1;
        if (!capture.callback(nullptr, -1, 0, 0)) return 0;
        auto next = Clock::now();
        while (capture.running()) {
            while (g_main_context_iteration(context, false)) {}
            if (xdp_session_get_session_state(session) != XDP_SESSION_ACTIVE)
                return capture.fail("Screen sharing ended.");
            int wait = 40;
            if (canvas.dirty && canvas.ready()) {
                auto now = Clock::now();
                if (now >= next) {
                    if (!canvas.compose()) return capture.fail("Invalid or oversized monitor layout.");
                    if (!capture.callback(canvas.pixels.get(), canvas.width, canvas.height, canvas.width * 4)) break;
                    next = now + std::chrono::nanoseconds(1000000000 / rate);
                } else {
                    wait = std::min(wait, int(std::chrono::ceil<std::chrono::milliseconds>(next - now).count()));
                }
            }
            int result = pw_loop_iterate(loop, wait);
            if (result < 0 && result != -EINTR) return capture.fail("PipeWire loop failed.");
        }
        return *capture.error ? -1 : 0;
    }
};
}

extern "C" int hk_screen_capture(int portal, int rate, Callback callback, char* error, int capacity) {
    if (!callback || rate < 1 || !error || capacity <= 0) return -1;
    error[0] = 0;
    Capture capture{callback, error, capacity};
    return portal ? Portal(capture).read(false, rate, nullptr, nullptr) : capture.fail("Expected portal capture.");
}

extern "C" int hk_screen_capture_v2(int multiple, int rate, Callback callback, const char* restore,
                                    void (*onToken)(const char*), char* error, int capacity) {
    if (!callback || rate < 1 || !error || capacity <= 0) return -1;
    error[0] = 0;
    Capture capture{callback, error, capacity};
    return Portal(capture).read(multiple != 0, rate, restore, onToken);
}

extern "C" int hk_screen_x11(xcb_connection_t* display, int index, int rate, Callback callback,
                              char* error, int capacity) {
    if (!callback || rate < 1 || !error || capacity <= 0) return -1;
    error[0] = 0;
    Capture capture{callback, error, capacity};
    return capture.x11(display, index, rate);
}

#ifdef HK_X11_RANDR
// Extension discovery can block, so it runs during the bounded XCB connection setup.
extern "C" int hk_screen_x11_randr(xcb_connection_t* display) {
    if (!display || xcb_connection_has_error(display)) return 0;
    auto* version = xcb_randr_query_version_reply(display, xcb_randr_query_version(display, 1, 5), nullptr);
    if (!version) return 0;
    bool supported = version->major_version > 1 || (version->major_version == 1 && version->minor_version >= 5);
    std::free(version);
    return supported;
}

extern "C" int hk_screen_x11_monitor(xcb_connection_t* display, int index, int rate, Callback callback,
                                     const char* name, DisplayFound found, char* error, int capacity) {
    if (!callback || rate < 1 || !error || capacity <= 0 || (!name && !found)) return -1;
    error[0] = 0;
    Capture capture{callback, error, capacity};
    return capture.x11(display, index, rate, name, found);
}
#endif
