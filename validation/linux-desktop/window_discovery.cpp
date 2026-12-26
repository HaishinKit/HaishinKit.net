// Link the production window.cpp with these test doubles. No X server needed.
#include <xcb/composite.h>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <string_view>
#include <unistd.h>
#include <vector>

extern "C" int hk_windows(void (*)(uint32_t, uint32_t, const char*, int));

enum class Case {
    LostList, LostAfterFirst, AtomError, ListError, MetadataError, InvalidType,
    Empty, MissingAtom, MissingList, Vanished, Normal
};
static Case scenario;
static std::vector<uint32_t> seen;
static constexpr uint32_t windows[] = {11, 22};
static const uint32_t owner = getpid() + 1;
enum : xcb_atom_t { List = 100, Pid, Title, Utf8 };

template<class T> static T* reply(size_t extra = 0) {
    return static_cast<T*>(std::calloc(1, sizeof(T) + extra));
}

static xcb_get_property_reply_t* property(xcb_atom_t type, uint8_t format, const void* data, uint32_t count) {
    auto bytes = count * format / 8;
    auto r = reply<xcb_get_property_reply_t>(bytes);
    r->type = type;
    r->format = format;
    r->value_len = count;
    if (bytes) std::memcpy(r + 1, data, bytes);
    return r;
}

struct xcb_connection_t { int error{}; uint32_t window{}; };
extern "C" {
xcb_connection_t* xcb_connect(const char*, int* index) {
    *index = 0;
    return new xcb_connection_t;
}
void xcb_disconnect(xcb_connection_t* c) { delete c; }
int xcb_connection_has_error(xcb_connection_t* c) { return c->error; }
const xcb_setup_t* xcb_get_setup(xcb_connection_t*) { static xcb_setup_t s{}; return &s; }
xcb_screen_iterator_t xcb_setup_roots_iterator(const xcb_setup_t*) {
    static xcb_screen_t screen{};
    screen.root = 1;
    return {&screen, 1, 0};
}
xcb_composite_query_version_cookie_t xcb_composite_query_version(xcb_connection_t*, uint32_t, uint32_t) { return {1}; }
xcb_composite_query_version_reply_t* xcb_composite_query_version_reply(
    xcb_connection_t*, xcb_composite_query_version_cookie_t, xcb_generic_error_t**) {
    auto r = reply<xcb_composite_query_version_reply_t>();
    r->minor_version = 4;
    return r;
}
xcb_intern_atom_cookie_t xcb_intern_atom(xcb_connection_t*, uint8_t, uint16_t len, const char* name) {
    std::string_view s(name, len);
    if (s == "_NET_CLIENT_LIST") return {List};
    if (s == "_NET_WM_PID") return {Pid};
    if (s == "_NET_WM_NAME") return {Title};
    if (s == "UTF8_STRING") return {Utf8};
    std::abort();
}
xcb_intern_atom_reply_t* xcb_intern_atom_reply(xcb_connection_t*, xcb_intern_atom_cookie_t k, xcb_generic_error_t**) {
    if ((scenario == Case::AtomError && k.sequence == List) ||
        (scenario == Case::MetadataError && k.sequence == Pid)) return nullptr;
    auto r = reply<xcb_intern_atom_reply_t>();
    r->atom = scenario == Case::MissingAtom && k.sequence == List ? 0u : k.sequence;
    return r;
}
xcb_get_property_cookie_t xcb_get_property(xcb_connection_t* c, uint8_t, xcb_window_t w, xcb_atom_t atom,
                                            xcb_atom_t, uint32_t, uint32_t) {
    c->window = w;
    return {atom};
}
xcb_get_property_reply_t* xcb_get_property_reply(xcb_connection_t* c, xcb_get_property_cookie_t k, xcb_generic_error_t** e) {
    if ((scenario == Case::LostList && k.sequence == List) ||
        (scenario == Case::LostAfterFirst && seen.size() == 1)) c->error = XCB_CONN_ERROR;
    if (c->error) return nullptr;
    if (k.sequence == List) {
        if (scenario == Case::ListError) return nullptr; // Request failed on a healthy connection.
        if (scenario == Case::InvalidType) return property(XCB_ATOM_CARDINAL, 32, windows, 2);
        if (scenario == Case::MissingList) return property(XCB_ATOM_NONE, 0, nullptr, 0);
        return property(XCB_ATOM_WINDOW, 32, windows, scenario == Case::Empty ? 0 : 2);
    }
    if (!k.sequence) return nullptr; // BadAtom if a missing atom is used as a key.
    if (scenario == Case::Vanished && c->window == windows[0]) {
        // BadWindow is a request error. The connection is still healthy.
        if (e) { *e = reply<xcb_generic_error_t>(); (*e)->error_code = XCB_WINDOW; }
        return nullptr;
    }
    if (k.sequence == Pid) return property(XCB_ATOM_CARDINAL, 32, &owner, 1);
    if (k.sequence == Title) return property(Utf8, 8, "Test", 4);
    std::abort();
}
xcb_get_window_attributes_cookie_t xcb_get_window_attributes(xcb_connection_t*, xcb_window_t w) { return {w}; }
xcb_get_window_attributes_reply_t* xcb_get_window_attributes_reply(
    xcb_connection_t*, xcb_get_window_attributes_cookie_t, xcb_generic_error_t**) {
    auto r = reply<xcb_get_window_attributes_reply_t>();
    r->map_state = XCB_MAP_STATE_VIEWABLE;
    return r;
}
}

static bool check(Case test, const char* label, int expected, std::vector<uint32_t> ids) {
    scenario = test;
    seen.clear();
    int status = hk_windows([](uint32_t w, uint32_t, const char*, int) { seen.push_back(w); });
    bool ok = status == expected && ids == seen;
    std::printf("%s %-25s result=%d expected=%d callbacks=%zu", ok ? "PASS" : "FAIL", label, status, expected, seen.size());
    for (auto w : seen) std::printf(" %u", w);
    std::puts("");
    return ok;
}
int main() {
    bool ok = check(Case::LostList, "lost on _NET_CLIENT_LIST", -1, {});
    ok &= check(Case::LostAfterFirst, "lost after first callback", -1, {11});
    ok &= check(Case::AtomError, "client list atom failed", -1, {});
    ok &= check(Case::ListError, "root list request failed", -1, {});
    ok &= check(Case::MetadataError, "PID atom request failed", -1, {});
    ok &= check(Case::InvalidType, "unexpected list type", -1, {});
    ok &= check(Case::Empty, "empty list", 0, {});
    ok &= check(Case::MissingAtom, "missing list atom", 0, {});
    ok &= check(Case::MissingList, "missing list property", 0, {});
    ok &= check(Case::Vanished, "first window vanished", 0, {22});
    ok &= check(Case::Normal, "two normal windows", 0, {11, 22});
    return ok ? 0 : 1;
}
