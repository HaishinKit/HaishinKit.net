// EWMH lists only client windows. Always read the target's own Composite
// pixmap: never substitute a cropped desktop containing unrelated windows.
#include <xcb/composite.h>
#include <cstdlib>
#include <cstring>
#include <memory>
#include <optional>
#include <unistd.h>

namespace {
template<class T> auto own(T* reply) {
    return std::unique_ptr<T, decltype(&std::free)>(reply, std::free);
}

struct Display {
    int index{};
    xcb_connection_t* c = xcb_connect(nullptr, &index);
    ~Display() { if (c) xcb_disconnect(c); }

    xcb_screen_t* screen() {
        if (!c || xcb_connection_has_error(c)) return nullptr;
        auto it = xcb_setup_roots_iterator(xcb_get_setup(c));
        for (int i = 0; i < index && it.rem; ++i) xcb_screen_next(&it);
        auto version = own(xcb_composite_query_version_reply(c, xcb_composite_query_version(c, 0, 4), nullptr));
        return version && (version->major_version || version->minor_version >= 2) && it.rem ? it.data : nullptr;
    }

    // With only_if_exists, a valid reply may contain XCB_ATOM_NONE.
    std::optional<xcb_atom_t> atom(const char* name) {
        auto r = own(xcb_intern_atom_reply(c, xcb_intern_atom(c, 1, std::strlen(name), name), nullptr));
        if (!r) return std::nullopt;
        return r->atom;
    }

    auto propertyReply(xcb_window_t w, xcb_atom_t key, xcb_atom_t type, int size) {
        return own(xcb_get_property_reply(c, xcb_get_property(c, 0, w, key, type, 0, size), nullptr));
    }

    auto property(xcb_window_t w, xcb_atom_t key, xcb_atom_t type, uint8_t format, int size) {
        auto result = propertyReply(w, key, type, size);
        if (result && (result->type != type || result->format != format)) result.reset();
        return result;
    }

    uint32_t owner(xcb_window_t w, xcb_atom_t pid) {
        auto reply = property(w, pid, XCB_ATOM_CARDINAL, 32, 1);
        if (!reply || reply->value_len != 1) return 0;
        return *static_cast<uint32_t*>(xcb_get_property_value(reply.get()));
    }

    bool visible(xcb_window_t w) {
        auto a = own(xcb_get_window_attributes_reply(c, xcb_get_window_attributes(c, w), nullptr));
        return a && a->map_state == XCB_MAP_STATE_VIEWABLE && !a->override_redirect;
    }

    bool success(xcb_void_cookie_t request) {
        return !own(xcb_request_check(c, request)) && !xcb_connection_has_error(c);
    }
};
}

using Found = void (*)(uint32_t, uint32_t, const char*, int);
extern "C" int hk_windows(Found found) {
    Display d;
    auto screen = d.screen();
    if (!screen || !found) return -1;
    // Only a successful root query can establish that the list is absent or empty.
    auto list = d.atom("_NET_CLIENT_LIST");
    if (!list) return -1;
    if (*list == XCB_ATOM_NONE) return 0;
    auto clients = d.propertyReply(screen->root, *list, XCB_ATOM_WINDOW, 512);
    if (!clients) return -1;
    if (clients->type == XCB_ATOM_NONE) return 0;
    if (clients->type != XCB_ATOM_WINDOW || clients->format != 32) return -1;
    if (!clients->value_len) return 0;
    auto windows = static_cast<uint32_t*>(xcb_get_property_value(clients.get()));
    auto pid = d.atom("_NET_WM_PID"), name = d.atom("_NET_WM_NAME"), utf8 = d.atom("UTF8_STRING");
    if (!pid || !name || !utf8) return -1;
    if (!*pid || !*name || !*utf8) return 0;
    for (uint32_t i = 0; i < clients->value_len; ++i) {
        auto w = windows[i];
        auto process = d.owner(w, *pid);
        if (!process || process == static_cast<uint32_t>(getpid()) || !d.visible(w)) continue;
        auto title = d.property(w, *name, *utf8, 8, 256);
        if (title && title->value_len)
            found(w, process, static_cast<char*>(xcb_get_property_value(title.get())), title->value_len);
    }
    // Let the caller discard partial callbacks and retain the last complete list.
    return xcb_connection_has_error(d.c) ? -1 : 0;
}

// The connection owns the redirection and pixmaps and releases them on every exit.
using Frame = int (*)(const uint8_t*, int, int);
extern "C" int hk_capture_window(uint32_t window, uint32_t process, Frame receive) {
    Display d;
    auto screen = d.screen();
    if (!screen || !process || !receive || !window || window == screen->root) return -1;
    auto c = d.c;
    uint32_t mask = XCB_EVENT_MASK_STRUCTURE_NOTIFY;
    if (!d.success(xcb_change_window_attributes_checked(c, window, XCB_CW_EVENT_MASK, &mask)) ||
        d.owner(window, d.atom("_NET_WM_PID").value_or(XCB_ATOM_NONE)) != process || !d.visible(window) ||
        !d.success(xcb_composite_redirect_window_checked(c, window, XCB_COMPOSITE_REDIRECT_AUTOMATIC))) return -1;
    auto pixmap = xcb_generate_id(c);
    for (;;) {
        if (!d.success(xcb_composite_name_window_pixmap_checked(c, window, pixmap))) return -1;
        auto g = own(xcb_get_geometry_reply(c, xcb_get_geometry(c, pixmap), nullptr));
        if (!g || (g->depth != 24 && g->depth != 32) || g->width < 2 || g->height < 2 ||
            g->width > 8192 || g->height > 8192 || g->width * g->height > 16777216) return -1;
        auto image = own(xcb_get_image_reply(c, xcb_get_image(c, XCB_IMAGE_FORMAT_Z_PIXMAP, pixmap,
            0, 0, g->width, g->height, UINT32_MAX), nullptr));
        xcb_free_pixmap(c, pixmap);
        if (!image || xcb_get_image_data_length(image.get()) != g->width * g->height * 4) return -1;
        // Do not follow reused window IDs or keep sending a minimized window.
        while (auto e = own(xcb_poll_for_event(c))) {
            int event = e->response_type & 127;
            if (event == XCB_DESTROY_NOTIFY || event == XCB_UNMAP_NOTIFY) return -1;
        }
        int result = receive(xcb_get_image_data(image.get()), g->width, g->height);
        if (result <= 0) return result;
    }
}
