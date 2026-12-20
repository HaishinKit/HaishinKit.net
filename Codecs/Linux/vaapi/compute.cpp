#include "surface.h"

#ifdef VA_SURFACE_ATTRIB_MEM_TYPE_DRM_PRIME_2
#define CL_TARGET_OPENCL_VERSION 120
#include <CL/cl_va_api_media_sharing_intel.h>
#include <algorithm>
#include <cmath>
#include <dlfcn.h>
#include "compose.h"

extern "C" AVBufferRef *hk_va_surface_pool(int, int, int) noexcept;
extern "C" hkva::Image *hk_va_surface_upload(AVBufferRef *, uint8_t *, int, hkva::Layout *) noexcept;
extern "C" int hk_va_surface_copy(hkva::Image *, uint8_t *, int) noexcept;

namespace hkva {
namespace {
// Keep the loader optional even if the build machine has OpenCL installed.
struct Api {
    void *library = dlopen("libOpenCL.so.1", RTLD_NOW | RTLD_LOCAL);
    ~Api() { if (library) dlclose(library); }

#define HK_CL(name) decltype(&cl##name) name = library ? reinterpret_cast<decltype(name)>(dlsym(library, "cl" #name)) : nullptr
    HK_CL(GetPlatformIDs);
    HK_CL(GetDeviceInfo);
    HK_CL(GetExtensionFunctionAddressForPlatform);
    HK_CL(CreateContext);
    HK_CL(ReleaseContext);
    HK_CL(CreateCommandQueue);
    HK_CL(ReleaseCommandQueue);
    HK_CL(CreateProgramWithSource);
    HK_CL(BuildProgram);
    HK_CL(ReleaseProgram);
    HK_CL(CreateKernel);
    HK_CL(ReleaseKernel);
    HK_CL(CreateBuffer);
    HK_CL(ReleaseMemObject);
    HK_CL(GetImageInfo);
    HK_CL(SetKernelArg);
    HK_CL(EnqueueNDRangeKernel);
    HK_CL(EnqueueWriteBuffer);
    HK_CL(Finish);
#undef HK_CL

    bool available() const {
        return GetPlatformIDs && GetDeviceInfo && GetExtensionFunctionAddressForPlatform &&
            CreateContext && ReleaseContext && CreateCommandQueue && ReleaseCommandQueue &&
            CreateProgramWithSource && BuildProgram && ReleaseProgram && CreateKernel && ReleaseKernel &&
            CreateBuffer && ReleaseMemObject && GetImageInfo && SetKernelArg && EnqueueNDRangeKernel &&
            EnqueueWriteBuffer && Finish;
    }
};

struct ComputeLayer {
    const uint8_t *alpha;
    int alphaSize, format;
    float radius;
    int maskWidth, maskHeight;

    bool valid(const Image *input, const int *rect, bool hlg) const {
        if (!input || !input->valid() || format < 0 || format > 3 ||
            (!hlg && format != 0 && format != 3) || (format == 2) != input->layout.p010()) return false;
        return alphaSize == (alpha ? int(input->layout.width * input->layout.height) : 0) &&
            maskWidth > 0 && maskHeight > 0 && maskWidth <= 8192 && maskHeight <= 8192 &&
            std::isfinite(radius) && radius >= 0 && radius * 2 <= maskWidth && radius * 2 <= maskHeight &&
            !((rect[0] | rect[1] | rect[2] | rect[3]) & 1) &&
            rect[0] >= -8192 && rect[0] <= 8192 && rect[1] >= -8192 && rect[1] <= 8192 &&
            rect[2] >= 2 && rect[2] <= 8192 && rect[3] >= 2 && rect[3] <= 8192 &&
            rect[4] >= 0 && rect[4] <= 255;
    }
};

struct Compute : Api {
    AVBufferRef *pool = nullptr;
    cl_context context = nullptr;
    cl_command_queue queue = nullptr;
    cl_kernel composite = nullptr, publish = nullptr;
    cl_mem pixels = nullptr, alpha = nullptr;
    int capacity = 0;
    size_t blocks[2]{};
    bool hlg = false;
    clCreateFromVA_APIMediaSurfaceINTEL_fn fromSurface = nullptr;
    clEnqueueAcquireVA_APIMediaSurfacesINTEL_fn acquire = nullptr;
    clEnqueueReleaseVA_APIMediaSurfacesINTEL_fn release = nullptr;

    ~Compute() {
        if (alpha) ReleaseMemObject(alpha);
        if (pixels) ReleaseMemObject(pixels);
        if (composite) ReleaseKernel(composite);
        if (publish) ReleaseKernel(publish);
        if (queue) ReleaseCommandQueue(queue);
        if (context) ReleaseContext(context);
        av_buffer_unref(&pool);
    }

    static constexpr int probeSize = 64;
    bool open(int width, int height, bool outputHlg) {
        cl_platform_id platforms[16]{};
        if (!available() || GetPlatformIDs(16, platforms, nullptr) ||
            !(pool = hk_va_surface_pool(probeSize, probeSize, outputHlg))) return false;
        auto va = display(pool);
        cl_device_id device = nullptr;
        for (auto platform : platforms) {
            if (!platform) break;
            auto get = [&](const char *name) { return GetExtensionFunctionAddressForPlatform(platform, name); };
            auto devices = reinterpret_cast<clGetDeviceIDsFromVA_APIMediaAdapterINTEL_fn>(
                get("clGetDeviceIDsFromVA_APIMediaAdapterINTEL"));
            cl_device_type type = 0;
            if (!devices || devices(platform, CL_VA_API_DISPLAY_INTEL, va, CL_PREFERRED_DEVICES_FOR_VA_API_INTEL,
                    1, &device, nullptr) || !device || GetDeviceInfo(device, CL_DEVICE_TYPE, sizeof(type), &type, nullptr) ||
                    !(type & CL_DEVICE_TYPE_GPU)) continue;
            fromSurface = reinterpret_cast<decltype(fromSurface)>(get("clCreateFromVA_APIMediaSurfaceINTEL"));
            acquire = reinterpret_cast<decltype(acquire)>(get("clEnqueueAcquireVA_APIMediaSurfacesINTEL"));
            release = reinterpret_cast<decltype(release)>(get("clEnqueueReleaseVA_APIMediaSurfacesINTEL"));
            if (!fromSurface || !acquire || !release) continue;
            const cl_context_properties properties[] = {
                CL_CONTEXT_PLATFORM, reinterpret_cast<cl_context_properties>(platform),
                CL_CONTEXT_VA_API_DISPLAY_INTEL, reinterpret_cast<cl_context_properties>(va), 0
            };
            context = CreateContext(properties, 1, &device, nullptr, nullptr, nullptr);
            if (context) break;
        }
        if (!context || !(queue = CreateCommandQueue(context, device, 0, nullptr))) return false;
        hlg = outputHlg;

        const char *code = source;
        auto program = CreateProgramWithSource(context, 1, &code, nullptr, nullptr);
        if (!program) return false;
        if (!BuildProgram(program, 1, &device, hlg ? "-DHLG=1" : "-DHLG=0", nullptr, nullptr)) {
            composite = CreateKernel(program, "composite", nullptr);
            publish = CreateKernel(program, "publish", nullptr);
        }
        ReleaseProgram(program);
        if (!composite || !publish) return false;
        blocks[0] = blocks[1] = probeSize / 2;
        const size_t area = size_t(width) * height;
        pixels = CreateBuffer(context, CL_MEM_READ_WRITE,
            std::max(area, size_t(probeSize * probeSize)) / 4 * (hlg ? 64 : 6), nullptr, nullptr);
        if (!pixels) return false;
        auto *frames = reinterpret_cast<AVHWFramesContext *>(pool->data);
        if (!frames->device_ref || !verifySharing(frames->device_ref)) return false;
        auto *output = surfacePool(frames->device_ref, width, height, hlg);
        av_buffer_unref(&pool);
        pool = output;
        blocks[0] = width / 2;
        blocks[1] = height / 2;
        return pool != nullptr;
    }

    template<class... Args> bool run(cl_kernel kernel, const Args &...args) {
        cl_uint index = 0;
        return ((!SetKernelArg(kernel, index++, sizeof(args), &args)) && ...) &&
            !EnqueueNDRangeKernel(queue, kernel, 2, nullptr, blocks, nullptr, 0, nullptr, nullptr);
    }

    struct Surface {
        AVFrame *frame = nullptr;
        cl_mem planes[2]{};
        VASurfaceID id = VA_INVALID_ID;
        bool acquired = false;

        bool share(Compute &c, bool p010, cl_mem_flags mode) {
            id = VASurfaceID(reinterpret_cast<uintptr_t>(frame->data[3]));
            for (int i = 0; i < 2; ++i) {
                auto image = planes[i] = c.fromSurface(c.context, mode, &id, i, nullptr);
                cl_image_format format{};
                size_t w = 0, h = 0;
                if (!image || c.GetImageInfo(image, CL_IMAGE_FORMAT, sizeof(format), &format, nullptr) ||
                    format.image_channel_order != (i ? CL_RG : CL_R) ||
                    format.image_channel_data_type != (p010 ? CL_UNORM_INT16 : CL_UNORM_INT8) ||
                    c.GetImageInfo(image, CL_IMAGE_WIDTH, sizeof(w), &w, nullptr) ||
                    c.GetImageInfo(image, CL_IMAGE_HEIGHT, sizeof(h), &h, nullptr) ||
                    w < size_t(frame->width >> i) || h < size_t(frame->height >> i)) return false;
            }
            acquired = !c.acquire(c.queue, 2, planes, 0, nullptr, nullptr);
            return acquired;
        }
    };

    // Some implementations expose the extension but cannot import P010,
    // or map the UV plane incorrectly. Check both planes and a masked
    // SDR overlay on a synthetic swatch once, never read back a live frame.
    bool verifySharing(AVBufferRef *device) {
        constexpr int n = probeSize, area = n * n;
        auto *sdr = surfacePool(device, n, n, false);
        if (!sdr) return false;
        uint16_t data[area * 3 / 2];
        uint8_t mask[area];
        auto *bytes = reinterpret_cast<uint8_t *>(data);
        std::memset(mask, 128, sizeof(mask));
        Layout layout{};
        auto solid = [&](AVBufferRef *target, bool p010, int y, int u, int v) {
            for (int i = 0; i < area * 3 / 2; ++i) {
                int value = i < area ? y : (i & 1) ? v : u;
                if (p010) data[i] = uint16_t(value << 6);
                else bytes[i] = uint8_t(value);
            }
            return hk_va_surface_upload(target, bytes, p010 ? sizeof(data) : sizeof(data) / 2, &layout);
        };
        Image *images[] = {
            hlg ? solid(pool, true, 373, 485, 517) : solid(pool, false, 76, 106, 182),
            solid(sdr, false, 235, 128, 128)
        };
        const int rects[] = {0, 0, n, n, 255, 0, 0, n, n, 255};
        ComputeLayer params[] = {{nullptr, 0, hlg ? 2 : 0, 0, n, n}, {mask, area, 0, 16, n, n}};
        auto *output = compose(2, images, rects, params);
        av_buffer_unref(&sdr);
        for (auto *image : images) if (image) image->release();
        if (!output) return false;
        bool ok = hk_va_surface_copy(output, bytes, sizeof(data)) == 0;
        output->release();
        if (!ok) return false;
        auto match = [&](int x, int y, int u, int v, int tolerance) {
            auto near = [&](int i, int expected) {
                if (hlg && (data[i] & 63)) return false;
                return std::abs((hlg ? data[i] >> 6 : bytes[i]) - expected) <= tolerance;
            };
            return near(x, y) && near(area + x, u) && near(area + x + 1, v);
        };
        return hlg ? match(0, 373, 485, 517, 0) && match(n / 2, 634, 509, 513, 1)
                   : match(0, 76, 106, 182, 0) && match(n / 2, 156, 117, 155, 0);
    }

    // Keep imported VA IDs, CL objects and the underlying decoder frames
    // alive until *all* releases finish, including on partial import failure.
    Image *compose(int count, Image *const *images, const int *rects, const ComputeLayer *params) {
        Surface surfaces[129];
        auto &out = surfaces[count];
        bool ok = (out.frame = av_frame_alloc()) && av_hwframe_get_buffer(pool, out.frame, 0) >= 0 &&
            out.share(*this, hlg, CL_MEM_WRITE_ONLY);
        for (int i = 0; i < count && ok; ++i) {
            const auto &p = params[i];
            const int *r = rects + i * 5;
            auto &s = surfaces[i];
            auto *image = images[i];
            ok = p.valid(image, r, hlg) && (s.frame = av_frame_alloc()) && attach(s.frame, pool, image, false) &&
                s.share(*this, image->layout.p010(), CL_MEM_READ_ONLY);
            if (!ok) break;
            if (p.alphaSize > capacity) {
                if (alpha) ReleaseMemObject(alpha);
                alpha = CreateBuffer(context, CL_MEM_READ_ONLY, p.alphaSize, nullptr, nullptr);
                capacity = alpha ? p.alphaSize : 0;
            }
            if (p.alpha && (!alpha || EnqueueWriteBuffer(queue, alpha, CL_FALSE, 0, p.alphaSize, p.alpha, 0, nullptr, nullptr))) {
                ok = false;
                break;
            }
            int src[] = {int(image->layout.width), int(image->layout.height), r[4], p.format};
            int dst[] = {r[0], r[1], r[2], r[3]};
            int mask[] = {p.maskWidth, p.maskHeight};
            ok = run(composite, s.planes[0], s.planes[1], p.alpha ? alpha : nullptr,
                pixels, src, dst, mask, p.radius, int(!i));
        }
        if (ok) ok = run(publish, pixels, out.planes[0], out.planes[1]);
        for (auto &s : surfaces)
            if (s.acquired && release(queue, 2, s.planes, 0, nullptr, nullptr)) ok = false;
        if (Finish(queue)) ok = false;
        for (auto &s : surfaces)
            for (auto image : s.planes) if (image) ReleaseMemObject(image);
        auto result = ok ? exportFrame(out.frame, hlg) : nullptr;
        for (auto &s : surfaces) av_frame_free(&s.frame);
        return result;
    }
};
}
}

using namespace hkva;
extern "C" Compute *hk_va_compute_create(int width, int height, int hlg) noexcept {
    if (width < 2 || height < 2 || width > 8192 || height > 8192 || ((width | height) & 1)) return nullptr;
    std::unique_ptr<Compute> c(new(std::nothrow) Compute);
    return c && c->open(width, height, hlg != 0) ? c.release() : nullptr;
}

extern "C" void hk_va_compute_destroy(Compute *c) noexcept { delete c; }

extern "C" Image *hk_va_compute_compose(Compute *c, int count, Image *const *images, const int *rects,
                                        const ComputeLayer *params, Layout *layout) noexcept {
    if (!c || count < 1 || count > 128 || !images || !rects || !params || !layout) return nullptr;
    auto result = c->compose(count, images, rects, params);
    if (result) *layout = result->layout;
    return result;
}
#endif
