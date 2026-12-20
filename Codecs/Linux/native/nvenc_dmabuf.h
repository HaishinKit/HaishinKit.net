#pragma once
#include "cuda_egl.h"

namespace hk {
struct DmaBufInput {
    using Register = CUresult(CUgraphicsResource *, EGLImageKHR, unsigned);
    using Frame = CUresult(CUeglFrame *, CUgraphicsResource, unsigned, unsigned);
    CUdeviceptr buffer = 0;
    size_t pitch = 0;
    CUcontext context;
    tcuCtxPushCurrent_v2 *push;
    tcuCtxPopCurrent_v2 *pop;
    tcuMemAllocPitch_v2 *allocate;
    tcuMemFree_v2 *freeMemory;
    tcuMemcpy2D_v2 *copy;
    Register *acquire;
    Frame *frame;
    tcuGraphicsUnregisterResource *release;
    CUresult (*sync)();

    DmaBufInput(NvidiaLibrary &cuda, void *ctx)
        : context(static_cast<CUcontext>(ctx)),
          push(cuda.symbol<tcuCtxPushCurrent_v2>("cuCtxPushCurrent_v2")),
          pop(cuda.symbol<tcuCtxPopCurrent_v2>("cuCtxPopCurrent_v2")),
          allocate(cuda.symbol<tcuMemAllocPitch_v2>("cuMemAllocPitch_v2")),
          freeMemory(cuda.symbol<tcuMemFree_v2>("cuMemFree_v2")),
          copy(cuda.symbol<tcuMemcpy2D_v2>("cuMemcpy2D_v2")),
          acquire(cuda.symbol<Register>("cuGraphicsEGLRegisterImage")),
          frame(cuda.symbol<Frame>("cuGraphicsResourceGetMappedEglFrame")),
          release(cuda.symbol<tcuGraphicsUnregisterResource>("cuGraphicsUnregisterResource")),
          sync(cuda.symbol<CUresult()>("cuCtxSynchronize")) {}

    ~DmaBufInput() {
        if (buffer && !push(context)) {
            freeMemory(buffer);
            CUcontext previous;
            pop(&previous);
        }
    }

    bool prepare(int width, int height, bool p010, int surfaceWidth, int surfaceHeight, int fd, int uvFd,
                 int yOffset, int yPitch, int uvOffset, int uvPitch, uint64_t modifier, uint64_t uvModifier) {
        const int bytes = width * (p010 ? 2 : 1);
        if (!push || !pop || !allocate || !freeMemory || !copy || !acquire || !frame || !release || !sync ||
            fd < 0 || uvFd < 0 || surfaceWidth < width || surfaceHeight < height ||
            surfaceWidth > 8192 || surfaceHeight > 8192 || yOffset < 0 || uvOffset < 0 ||
            yPitch < bytes || uvPitch < bytes) return false;

        static const EglDevice egl(cudaDevice());
        if (!egl.display) return false;
        auto image = egl.importImage(p010, surfaceWidth, surfaceHeight, fd, uvFd,
                                yOffset, yPitch, uvOffset, uvPitch, modifier, uvModifier);
        if (!image) return false;
        bool ok = false;
        if (!push(context)) {
            CUgraphicsResource resource{};
            if (!acquire(&resource, image, 1 /* CU_GRAPHICS_REGISTER_FLAGS_READ_ONLY */)) {
                CUeglFrame mapped{};
                if (!frame(&mapped, resource, 0, 0) &&
                    (mapped.frameType == CU_EGL_FRAME_TYPE_ARRAY ||
                        (yPitch == uvPitch && mapped.pitch == static_cast<unsigned>(yPitch))))
                    ok = transfer(mapped, width, height, bytes, p010);
                // Even on partial failure, finish all reads before returning the image.
                if (sync()) ok = false;
                if (release(resource)) ok = false;
            }
            CUcontext previous;
            if (pop(&previous)) ok = false;
        }
        return egl.release(egl.display, image) && ok;
    }

    bool transfer(const CUeglFrame &src, unsigned width, unsigned height, unsigned bytes, bool p010) {
        if (src.planeCount != 2 || src.width < width || src.height < height ||
            src.cuFormat != (p010 ? CU_AD_FORMAT_UNSIGNED_INT16 : CU_AD_FORMAT_UNSIGNED_INT8)) return false;
        if (!buffer && allocate(&buffer, &pitch, bytes, height * 3 / 2, 16)) return false;
        for (int i = 0; i < 2; i++) {
            CUDA_MEMCPY2D plane{};
            if (src.frameType == CU_EGL_FRAME_TYPE_ARRAY) {
                plane.srcMemoryType = CU_MEMORYTYPE_ARRAY;
                plane.srcArray = src.frame.pArray[i];
                if (!plane.srcArray) return false;
            } else if (src.frameType == CU_EGL_FRAME_TYPE_PITCH && src.pitch >= bytes) {
                plane.srcMemoryType = CU_MEMORYTYPE_DEVICE;
                plane.srcDevice = reinterpret_cast<CUdeviceptr>(src.frame.pPitch[i]);
                if (!plane.srcDevice) return false;
                plane.srcPitch = src.pitch;
            } else return false;
            plane.WidthInBytes = bytes;
            plane.Height = i ? height / 2 : height;
            plane.dstMemoryType = CU_MEMORYTYPE_DEVICE;
            plane.dstDevice = buffer;
            plane.dstPitch = pitch;
            plane.dstY = i ? height : 0;
            if (copy(&plane)) return false;
        }
        return true;
    }
};
}
