#include "encoder.h"
#include <climits>
#if defined(HK_NVENC) || defined(HK_NVDEC)
#include "nvidia_loader.h"

// CUDA_VISIBLE_DEVICES can reorder the GPU list. Resolve a stable OS identity
// with the driver and retain its ordinal for all subsequent codec contexts.
extern "C" int hk_cuda_select_adapter(uint64_t luid, const char *pci) noexcept {
    auto cuda = hk::NvidiaLibrary::cuda();
    auto init = cuda.symbol<int(unsigned)>("cuInit");
    if (!init || init(0)) return -1;
    int selected = -1;
#ifdef _WIN32
    auto count = cuda.symbol<int(int *)>("cuDeviceGetCount");
    auto device = cuda.symbol<int(int *, int)>("cuDeviceGet");
    auto identify = cuda.symbol<int(char *, unsigned *, int)>("cuDeviceGetLuid");
    int size = 0;
    if (!luid || !count || !device || !identify || count(&size)) return -1;
    for (int i = 0; i < size; ++i) {
        int candidate;
        uint64_t id = 0;
        unsigned mask = 0;
        if (!device(&candidate, i) && !identify(reinterpret_cast<char *>(&id), &mask, candidate)
                && id == luid) {
            selected = candidate;
            break;
        }
    }
#else
    auto find = cuda.symbol<int(int *, const char *)>("cuDeviceGetByPCIBusId");
    if (!pci || !find || find(&selected, pci)) return -1;
#endif
    if (selected < 0) return -1;
    int unset = -1;
    return hk::cudaOrdinal.compare_exchange_strong(unset, selected) || unset == selected ? 0 : -1;
}
#endif

extern "C" Encoder *hk_hw_create(int backend, Settings settings) noexcept {
    try {
#ifdef HK_NVENC
        if (backend == 0) return open_nvenc(settings);
#endif
#ifdef HK_VAAPI
        if (backend == 1 && settings.codec == 0) return open_vaapi(settings);
#endif
    } catch (...) {}
    return nullptr;
}

extern "C" int hk_hw_encode(Encoder *encoder, const uint8_t *nv12, int force,
                            const uint8_t **out, int *key) noexcept {
    try {
        if (encoder->encode(nv12, force, *key) && encoder->bytes.size() <= INT_MAX) {
            *out = encoder->bytes.data();
            return static_cast<int>(encoder->bytes.size());
        }
    } catch (...) {}
    return -1;
}

extern "C" int hk_hw_bitrate(Encoder *encoder, int bitrate) noexcept {
    return encoder->bitrate(bitrate) ? bitrate : 0;
}

extern "C" void hk_hw_destroy(Encoder *encoder) noexcept {
    delete encoder;
}
