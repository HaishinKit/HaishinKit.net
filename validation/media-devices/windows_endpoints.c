// Minimal 64-bit COM tables for WindowsDiscoveryChecks. No device is opened.
#include <stdint.h>
#include <stdlib.h>

#ifdef _WIN32
#define API __declspec(dllexport)
__declspec(dllimport) void *CoTaskMemAlloc(size_t);
__declspec(dllimport) void CoTaskMemFree(void *);
#else
#define API
#define CoTaskMemAlloc malloc
#define CoTaskMemFree free
#endif

enum { OK, BAD_IDS, BAD_LABELS, CAMERAS, MICROPHONES, STARTUP, SPEAKERS, ITEM };
enum { DENIED = (int)0x80070005, INVALID = (int)0x80070057, MISSING = (int)0xc00d36e6 };
typedef struct { void **slots; int kind, index; } Object;
static int scenario, live, com, mf, failed, scans;

API void configure(int test) { scenario = test; scans = 0; }
API int complete(void) {
    return !failed && !live && !com && !mf && scans == (scenario == STARTUP ? 1 : 3);
}
static Object *create(void **slots, int kind, int index) {
    Object *item = malloc(sizeof(*item));
    *item = (Object){slots, kind, index};
    ++live;
    return item;
}
static uint32_t release(Object *item) {
    free(item);
    --live;
    return 0;
}
static uint16_t *text(Object *item, int label) {
    uint16_t *s = CoTaskMemAlloc(3 * sizeof(*s));
    s[0] = item->kind - (label ? 'a' - 'A' : 0);
    s[1] = '0' + item->index;
    s[2] = 0;
    return s;
}
API int CoInitializeEx(void *reserved, uint32_t mode) {
    if (reserved || mode || com) failed = 1;
    ++com;
    return 0;
}
API void CoUninitialize(void) {
    if (live || mf || --com != 0) failed = 1;
}
API int MFStartup(uint32_t version, uint32_t flags) {
    if (!version || flags || !com) failed = 1;
    if (scenario == STARTUP) return DENIED;
    ++mf;
    return 0;
}
API int MFShutdown(void) {
    if (live || --mf != 0) failed = 1;
    return 0;
}

// IMFAttributes and IMFActivate. Only the first DWORD of each GUID is needed here.
static int set_guid(Object *attrs, const uint32_t *key, const uint32_t *value) {
    if (*key != 0xc60ac5fe || (*value != 0x8ac3587a && *value != 0x14dd9a1c)) failed = 1;
    attrs->kind = *value == 0x8ac3587a ? 'c' : 'm';
    return 0;
}
API int MFCreateAttributes(Object **attrs, uint32_t capacity) {
    static void *slots[] = {[2] = release, [24] = set_guid};
    if (!mf || !capacity) failed = 1;
    *attrs = create(slots, 0, 0);
    return 0;
}
static int read_string(Object *item, const uint32_t *key, uint16_t **out, uint32_t *length) {
    int label = *key == 0x60d0e559, camera = item->kind == 'c';
    if (!label && *key != (camera ? 0x58f0aad8 : 0x30da9258)) failed = 1;
    if (item->index == 1) {
        if (scenario == BAD_IDS && !label) return camera ? INVALID : MISSING;
        if (scenario == BAD_LABELS && label) return camera ? DENIED : MISSING;
    }
    *out = text(item, label);
    *length = 2;
    return 0;
}
API int MFEnumDeviceSources(Object *attrs, Object ***items, uint32_t *count) {
    static void *slots[] = {[2] = release, [13] = read_string};
    ++scans;
    if (scenario == (attrs->kind == 'c' ? CAMERAS : MICROPHONES)) return DENIED;
    *count = 3;
    *items = CoTaskMemAlloc(3 * sizeof(Object *));
    for (int i = 0; i < 3; ++i) (*items)[i] = create(slots, attrs->kind, i);
    return 0;
}

// IPropertyStore, IMMDevice, IMMDeviceCollection and IMMDeviceEnumerator.
typedef struct { uint16_t type, reserved[3]; uint16_t *text; } Variant;
static int get_value(Object *store, const uint32_t *key, Variant *value) {
    if (*key != 0xa45c254e) failed = 1;
    if (scenario == BAD_LABELS && store->index == 1) return DENIED;
    value->type = 31;
    value->text = text(store, 1);
    ++live;
    return 0;
}
API int PropVariantClear(Variant *value) {
    if (value->text) { CoTaskMemFree(value->text); --live; }
    return 0;
}
static int open_store(Object *item, uint32_t mode, Object **store) {
    static void *slots[] = {[2] = release, [5] = get_value};
    if (mode) failed = 1;
    *store = create(slots, 's', item->index);
    return 0;
}
static int get_id(Object *item, uint16_t **id) {
    if (scenario == BAD_IDS && item->index == 1) return DENIED;
    *id = text(item, 0);
    return 0;
}
static int item(Object *list, uint32_t index, Object **device) {
    static void *slots[] = {[2] = release, [4] = open_store, [5] = get_id};
    if (scenario == ITEM && index == 1) return DENIED;
    *device = create(slots, list->kind, index);
    return 0;
}
static int count(Object *list, uint32_t *size) {
    *size = list->kind == 's' ? 3 : 0;
    return 0;
}
static int enumerate(Object *enumerator, uint32_t render, uint32_t active, Object **list) {
    static void *slots[] = {[2] = release, [3] = count, [4] = item};
    ++scans;
    if (render || active != 1) failed = 1;
    if (scenario == SPEAKERS) return DENIED;
    *list = create(slots, enumerator->kind, 0);
    return 0;
}
API int CoCreateInstance(const uint32_t *clsid, void *outer, uint32_t ctx, const uint32_t *iid, Object **out) {
    static void *slots[] = {[2] = release, [3] = enumerate};
    if (!com || outer || ctx != 1 || *clsid != 0xbcde0395 || *iid != 0xa95664d2) failed = 1;
    *out = create(slots, 's', 0);
    return 0;
}
