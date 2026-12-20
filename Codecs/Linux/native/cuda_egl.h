#pragma once
#include <dynlink_cuda.h>
#include <EGL/egl.h>
#include <EGL/eglext.h>

// Import completed DRM PRIME images through EGL. DMA-BUF descriptors are not
// CUDA opaque-fd handles. Keep EGL optional even in builds with its headers.
namespace hk {
struct EglDevice {
    void *module = dlopen("libEGL.so.1", RTLD_LOCAL | RTLD_NOW);
    PFNEGLGETPROCADDRESSPROC get = module
        ? reinterpret_cast<PFNEGLGETPROCADDRESSPROC>(dlsym(module, "eglGetProcAddress")) : nullptr;
    template<class T> T load(const char *name) const {
        return get ? reinterpret_cast<T>(get(name)) : nullptr;
    }
    PFNEGLCREATEIMAGEKHRPROC create = load<PFNEGLCREATEIMAGEKHRPROC>("eglCreateImageKHR");
    PFNEGLDESTROYIMAGEKHRPROC release = load<PFNEGLDESTROYIMAGEKHRPROC>("eglDestroyImageKHR");
    EGLDisplay display = EGL_NO_DISPLAY;

    explicit EglDevice(int device) {
        auto devices = load<PFNEGLQUERYDEVICESEXTPROC>("eglQueryDevicesEXT");
        auto query = load<PFNEGLQUERYDEVICEATTRIBEXTPROC>("eglQueryDeviceAttribEXT");
        auto platform = load<PFNEGLGETPLATFORMDISPLAYEXTPROC>("eglGetPlatformDisplayEXT");
        auto init = module ? reinterpret_cast<PFNEGLINITIALIZEPROC>(dlsym(module, "eglInitialize")) : nullptr;
        EGLDeviceEXT list[32]{};
        EGLint count = 0;
        if (!create || !release || !devices || !query || !platform || !init || !devices(32, list, &count)) return;
        for (int i = 0; i < count; ++i) {
            EGLAttrib ordinal = -1;
            // Match the CUDA context rather than relying on EGL enumeration order.
            if (!query(list[i], EGL_CUDA_DEVICE_NV, &ordinal) || ordinal != device) continue;
            auto candidate = platform(EGL_PLATFORM_DEVICE_EXT, list[i], nullptr);
            if (candidate && init(candidate, nullptr, nullptr)) { display = candidate; return; }
        }
    }
    EGLImageKHR importImage(bool p010, int surfaceWidth, int surfaceHeight, int fd, int uvFd,
                            int yOffset, int yPitch, int uvOffset, int uvPitch, uint64_t modifier, uint64_t uvModifier) const {
        constexpr int nv12 = 0x3231564e, p010Code = 0x30313050;
        EGLint attrs[] = {
            EGL_WIDTH, surfaceWidth, EGL_HEIGHT, surfaceHeight, EGL_LINUX_DRM_FOURCC_EXT, p010 ? p010Code : nv12,
            EGL_DMA_BUF_PLANE0_FD_EXT, fd, EGL_DMA_BUF_PLANE0_OFFSET_EXT, yOffset, EGL_DMA_BUF_PLANE0_PITCH_EXT, yPitch,
            EGL_DMA_BUF_PLANE1_FD_EXT, uvFd, EGL_DMA_BUF_PLANE1_OFFSET_EXT, uvOffset, EGL_DMA_BUF_PLANE1_PITCH_EXT, uvPitch,
            EGL_DMA_BUF_PLANE0_MODIFIER_LO_EXT, EGLint(modifier), EGL_DMA_BUF_PLANE0_MODIFIER_HI_EXT, EGLint(modifier >> 32),
            EGL_DMA_BUF_PLANE1_MODIFIER_LO_EXT, EGLint(uvModifier), EGL_DMA_BUF_PLANE1_MODIFIER_HI_EXT, EGLint(uvModifier >> 32),
            EGL_NONE
        };
        return create(display, EGL_NO_CONTEXT, EGL_LINUX_DMA_BUF_EXT, nullptr, attrs);
    }
    // The process-wide display can also be in use by other graphics libraries.
    // Do not eglTerminate it when a single codec is closed.
    ~EglDevice() { if (module) dlclose(module); }
};
}
