#pragma once
#if !defined(_WIN32) && __has_include(<EGL/egl.h>) && __has_include(<EGL/eglext.h>)
#include <EGL/egl.h>
#include <EGL/eglext.h>
#if defined(EGL_NV_device_cuda) && defined(EGL_EXT_image_dma_buf_import_modifiers)
#define HK_NVDEC_DMABUF
#include "cuda_egl.h"
#endif
#endif

// Valid only inside the display callback, with the decoder's CUDA context current.
// Transfer into an independent texture before releasing the single NVDEC output slot.
namespace hk {
struct NvdecTransfer {
    NvidiaLibrary &cuda;
    tcuMemcpy2D_v2 *copy;
    CUDA_MEMCPY2D source;
    unsigned width, height;
    bool p010;
};
}

#ifdef _WIN32
// CUDA D3D11 interop does not accept multi-planar textures. Write a private
// R32_UINT texture and let the mixer unpack the exact bytes into NV12 or P010.
extern "C" int hk_nvdec_copy_dxgi(hk::NvdecTransfer *transfer, void *texture) noexcept {
    auto &cuda = transfer->cuda;
    auto acquire = cuda.symbol<tcuGraphicsD3D11RegisterResource>("cuGraphicsD3D11RegisterResource");
    auto map = cuda.symbol<tcuGraphicsMapResources>("cuGraphicsMapResources");
    auto array = cuda.symbol<tcuGraphicsSubResourceGetMappedArray>("cuGraphicsSubResourceGetMappedArray");
    auto unmap = cuda.symbol<tcuGraphicsUnmapResources>("cuGraphicsUnmapResources");
    auto release = cuda.symbol<tcuGraphicsUnregisterResource>("cuGraphicsUnregisterResource");
    auto m = transfer->source;
    m.WidthInBytes = (m.WidthInBytes + 3) & ~size_t(3);
    CUgraphicsResource resource{};
    if (!texture || m.WidthInBytes > m.srcPitch || !acquire || !map || !array || !unmap || !release ||
        acquire(&resource, texture, 0)) return 0;
    bool ok = false;
    if (!map(1, &resource, nullptr)) {
        m.dstMemoryType = CU_MEMORYTYPE_ARRAY;
        ok = !array(&m.dstArray, resource, 0, 0) && !transfer->copy(&m);
        if (unmap(1, &resource, nullptr)) ok = false;
    }
    return !release(resource) && ok;
}
#elif defined(HK_NVDEC_DMABUF)
static bool copyPlanes(hk::NvdecTransfer &t, const CUeglFrame &dst, unsigned yPitch, unsigned uvPitch) {
    if (dst.planeCount != 2 || dst.width < t.width || dst.height < t.height ||
        dst.cuFormat != (t.p010 ? CU_AD_FORMAT_UNSIGNED_INT16 : CU_AD_FORMAT_UNSIGNED_INT8)) return false;
    for (int i = 0; i < 2; ++i) {
        auto plane = t.source;
        if (dst.frameType == CU_EGL_FRAME_TYPE_ARRAY) {
            plane.dstMemoryType = CU_MEMORYTYPE_ARRAY;
            plane.dstArray = dst.frame.pArray[i];
            if (!plane.dstArray) return false;
        } else if (dst.frameType == CU_EGL_FRAME_TYPE_PITCH && dst.pitch == yPitch && yPitch == uvPitch) {
            plane.dstMemoryType = CU_MEMORYTYPE_DEVICE;
            plane.dstDevice = reinterpret_cast<CUdeviceptr>(dst.frame.pPitch[i]);
            if (!plane.dstDevice) return false;
            plane.dstPitch = dst.pitch;
        } else return false;
        plane.srcY = i ? t.height : 0;
        plane.Height = i ? t.height / 2 : t.height;
        if (t.copy(&plane)) return false;
    }
    return true;
}

extern "C" int hk_nvdec_copy_dmabuf(hk::NvdecTransfer *transfer, int surfaceWidth, int surfaceHeight,
                                    int fd, int uvFd, int yOffset, int yPitch, int uvOffset, int uvPitch,
                                    uint64_t modifier, uint64_t uvModifier) noexcept {
    auto &cuda = transfer->cuda;
    auto acquire = cuda.symbol<CUresult(CUgraphicsResource *, EGLImageKHR, unsigned)>("cuGraphicsEGLRegisterImage");
    auto frame = cuda.symbol<CUresult(CUeglFrame *, CUgraphicsResource, unsigned, unsigned)>("cuGraphicsResourceGetMappedEglFrame");
    auto release = cuda.symbol<tcuGraphicsUnregisterResource>("cuGraphicsUnregisterResource");
    auto sync = cuda.symbol<CUresult()>("cuCtxSynchronize");
    static const hk::EglDevice egl(hk::cudaDevice());
    const int bytes = int(transfer->source.WidthInBytes);
    if (!egl.display || !acquire || !frame || !release || !sync || fd < 0 || uvFd < 0 ||
        surfaceWidth < int(transfer->width) || surfaceHeight < int(transfer->height) ||
        yPitch < bytes || uvPitch < bytes || yOffset < 0 || uvOffset < 0) return 0;
    auto image = egl.importImage(transfer->p010, surfaceWidth, surfaceHeight, fd, uvFd,
                                 yOffset, yPitch, uvOffset, uvPitch, modifier, uvModifier);
    if (!image) return 0;
    CUgraphicsResource resource{};
    bool ok = false;
    if (!acquire(&resource, image, 0)) {
        CUeglFrame dst{};
        ok = !frame(&dst, resource, 0, 0) && copyPlanes(*transfer, dst, yPitch, uvPitch);
        // Synchronize even on partial failure before recycling the VA surface.
        if (sync()) ok = false;
        if (release(resource)) ok = false;
    }
    return egl.release(egl.display, image) && ok;
}
#endif
