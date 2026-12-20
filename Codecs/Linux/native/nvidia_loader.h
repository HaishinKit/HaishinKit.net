#pragma once
#include <atomic>

#ifdef _WIN32
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>
#else
#include <dlfcn.h>
#endif

namespace hk {
// The bridge serves one immutable CUDA adapter for NVDEC, NVENC and EGL.
// Calling a legacy entry point without a preference still binds device zero.
inline std::atomic<int> cudaOrdinal{-1};
inline int cudaDevice() {
    int unset = -1;
    return cudaOrdinal.compare_exchange_strong(unset, 0) ? 0 : unset;
}

// Driver entry points are optional. Keep each module loaded until its owner's
// contexts, parser, and codec handles have all been released.
class NvidiaLibrary {
#ifdef _WIN32
    HMODULE module;
    explicit NvidiaLibrary(const wchar_t* name)
        : module(LoadLibraryExW(name, nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32)) {}
#else
    void* module;
    explicit NvidiaLibrary(const char* name)
        : module(dlopen(name, RTLD_NOW | RTLD_LOCAL)) {}
#endif
public:
    NvidiaLibrary(const NvidiaLibrary&) = delete;
    NvidiaLibrary& operator=(const NvidiaLibrary&) = delete;
    explicit operator bool() const { return module != nullptr; }

#ifdef _WIN32
    static NvidiaLibrary cuda() { return NvidiaLibrary(L"nvcuda.dll"); }
    static NvidiaLibrary nvdec() { return NvidiaLibrary(L"nvcuvid.dll"); }
    static NvidiaLibrary nvenc() { return NvidiaLibrary(L"nvEncodeAPI64.dll"); }
    ~NvidiaLibrary() { if (module) FreeLibrary(module); }
    template<class T> T* symbol(const char* name) const {
        auto address = module ? GetProcAddress(module, name) : nullptr;
        return reinterpret_cast<T*>(reinterpret_cast<void*>(address));
    }
#else
    static NvidiaLibrary cuda() { return NvidiaLibrary("libcuda.so.1"); }
    static NvidiaLibrary nvdec() { return NvidiaLibrary("libnvcuvid.so.1"); }
    static NvidiaLibrary nvenc() { return NvidiaLibrary("libnvidia-encode.so.1"); }
    ~NvidiaLibrary() { if (module) dlclose(module); }
    template<class T> T* symbol(const char* name) const {
        return module ? reinterpret_cast<T*>(dlsym(module, name)) : nullptr;
    }
#endif
};
}
