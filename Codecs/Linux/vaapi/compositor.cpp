#include "surface.h"

#ifdef VA_SURFACE_ATTRIB_MEM_TYPE_DRM_PRIME_2
#include <algorithm>
#include <cstdlib>
#include <va/va_vpp.h>

extern "C" AVBufferRef *hk_va_surface_pool(int width, int height, int hlg) noexcept;

namespace hkva {
constexpr int maxLayers = 128;
constexpr int batchSize = 16;

struct Compositor {
    AVBufferRef *pool = nullptr;
    VADisplay va = nullptr;
    VAConfigID config = VA_INVALID_ID;
    VAContextID context = VA_INVALID_ID;
    int width = 0, height = 0;
    bool testedScale = false, canScale = false;
    bool alpha = false, testedAlpha = false, hlg = false;
    int batchLimit = batchSize;
    // One reusable scale target for clipped rectangles. Never retain one per layer.
    std::unique_ptr<Compositor> scaler;
    AVFrame *black = nullptr;

    ~Compositor() {
        scaler.reset();
        av_frame_free(&black);
        if (context != VA_INVALID_ID) vaDestroyContext(va, context);
        if (config != VA_INVALID_ID) vaDestroyConfig(va, config);
        av_buffer_unref(&pool);
    }

    bool open(int w, int h, AVBufferRef *decoderDevice = nullptr, bool p010 = false) {
        hlg = p010;
        width = w;
        height = h;
        pool = decoderDevice ? surfacePool(decoderDevice, w, h, hlg) : hk_va_surface_pool(w, h, hlg);
        if (!pool) return false;
        va = display(pool);
        VAConfigAttrib format{VAConfigAttribRTFormat, hlg ? unsigned(VA_RT_FORMAT_YUV420_10) : unsigned(VA_RT_FORMAT_YUV420)};
        if (vaCreateConfig(va, VAProfileNone, VAEntrypointVideoProc, &format, 1, &config) != VA_STATUS_SUCCESS ||
            vaCreateContext(va, config, w, h, VA_PROGRESSIVE, nullptr, 0, &context) != VA_STATUS_SUCCESS)
            return false;
        VAProcPipelineCaps caps{};
        if (vaQueryVideoProcPipelineCaps(va, context, nullptr, 0, &caps) != VA_STATUS_SUCCESS) return false;
        alpha = (caps.blend_flags & VA_BLEND_GLOBAL_ALPHA) != 0;
        return true;
    }

    // Upload once per canvas for an empty/translucent bottom layer, or once
    // per decoder color mode for the conversion probe. No playback pixels.
    AVFrame *solid(uint16_t y, uint16_t u, uint16_t v) {
        AVFrame *gpu = av_frame_alloc(), *host = av_frame_alloc();
        if (host) {
            host->format = hlg ? AV_PIX_FMT_P010LE : AV_PIX_FMT_NV12;
            host->width = width;
            host->height = height;
        }
        bool ok = host && gpu && av_frame_get_buffer(host, 0) >= 0 && av_hwframe_get_buffer(pool, gpu, 0) >= 0;
        if (ok) {
            auto fill = [&](auto *samples, int stride, int rows, int a, int b) {
                for (int row = 0; row < rows; ++row) {
                    for (int x = 0; x < width; x += 2) { samples[x] = a; samples[x + 1] = b; }
                    samples += stride / sizeof(*samples);
                }
            };
            if (hlg) {
                fill(reinterpret_cast<uint16_t *>(host->data[0]), host->linesize[0], height, y << 6, y << 6);
                fill(reinterpret_cast<uint16_t *>(host->data[1]), host->linesize[1], height / 2, u << 6, v << 6);
            } else {
                fill(host->data[0], host->linesize[0], height, y, y);
                fill(host->data[1], host->linesize[1], height / 2, u, v);
            }
            ok = av_hwframe_transfer_data(gpu, host, 0) >= 0;
        }
        av_frame_free(&host);
        if (!ok) av_frame_free(&gpu);
        return gpu;
    }

    VARectangle canvas() const { return {0, 0, uint16_t(width), uint16_t(height)}; }
};

namespace {
// Keep imported surfaces, rectangles and blending data live through vaEndPicture.
// The managed caller holds the source Image references until synchronization.
struct Layer {
    VADisplay va = nullptr;
    AVFrame *input = nullptr;
    VABufferID buffer = VA_INVALID_ID;
    VARectangle source{}, destination{};
    VABlendState blend{};

    ~Layer() {
        if (buffer != VA_INVALID_ID) vaDestroyBuffer(va, buffer);
        av_frame_free(&input);
    }

    bool prepare(Compositor &c, AVFrame *frame, bool first, int opacity = 255, bool bt709 = false, bool full = false) {
        va = c.va;
        VAProcPipelineParameterBuffer params{};
        params.surface = VASurfaceID(reinterpret_cast<uintptr_t>(frame->data[3]));
        params.surface_region = &source;
        params.output_region = &destination;
        params.output_background_color = first ? 0xff000000u : 0;
        params.surface_color_standard = bt709 ? VAProcColorStandardBT709 : VAProcColorStandardBT601;
        params.output_color_standard = VAProcColorStandardBT601;
        if (c.hlg) params.surface_color_standard = params.output_color_standard = VAProcColorStandardBT2020;
#ifdef VA_SOURCE_RANGE_FULL
        params.input_color_properties.color_range = full ? VA_SOURCE_RANGE_FULL : VA_SOURCE_RANGE_REDUCED;
        params.output_color_properties.color_range = VA_SOURCE_RANGE_REDUCED;
#else
        if (full) return false;
#endif
        if (opacity != 255) {
            if (!c.alpha) return false;
            blend.flags = VA_BLEND_GLOBAL_ALPHA;
            blend.global_alpha = float(opacity) / 255.0f;
            params.blend_state = &blend;
        }
        return vaCreateBuffer(va, c.context, VAProcPipelineParameterBufferType, sizeof(params), 1,
                              &params, &buffer) == VA_STATUS_SUCCESS;
    }
};

bool render(Compositor &c, AVFrame *target, Layer *layers, int count) {
    const auto id = VASurfaceID(reinterpret_cast<uintptr_t>(target->data[3]));
    if (vaBeginPicture(c.va, c.context, id) != VA_STATUS_SUCCESS) return false;
    bool ok = true;
    for (int i = 0; i < count; ++i) {
        if (vaRenderPicture(c.va, c.context, &layers[i].buffer, 1) != VA_STATUS_SUCCESS) {
            ok = false;
            break;
        }
    }
    if (vaEndPicture(c.va, c.context) != VA_STATUS_SUCCESS || !ok) {
        vaSyncSurface(c.va, id);
        return false;
    }
    return true;
}

Image *submit(Compositor &c, Layer *layers, int count) {
    AVFrame *target = av_frame_alloc();
    if (!target) return nullptr;
    Image *image = nullptr;
    if (av_hwframe_get_buffer(c.pool, target, 0) >= 0 && render(c, target, layers, count))
        image = exportFrame(target, false); // synchronizes before releasing inputs
    av_frame_free(&target);
    return image;
}

bool background(Compositor &c, Layer &layer) {
    if (!c.black) c.black = c.hlg ? c.solid(64, 512, 512) : c.solid(16, 128, 128);
    layer.source = layer.destination = c.canvas();
    return c.black && layer.prepare(c, c.black, true);
}

// Keep intermediate targets on the same display. Synchronize before
// releasing their source surfaces, including on the last pass before reuse.
struct Picture {
    AVFrame *frame = nullptr;
    ~Picture() { av_frame_free(&frame); }

    bool draw(Compositor &c, Layer *layers, int count) {
        AVFrame *next = av_frame_alloc();
        if (!next || av_hwframe_get_buffer(c.pool, next, 0) < 0 || !render(c, next, layers, count) ||
            vaSyncSurface(c.va, VASurfaceID(reinterpret_cast<uintptr_t>(next->data[3]))) != VA_STATUS_SUCCESS) {
            av_frame_free(&next);
            return false;
        }
        av_frame_free(&frame);
        frame = next;
        return true;
    }
};

// Some drivers advertise global alpha but render an opaque overlay. Verify
// the actual blend on a synthetic image once before accepting transparency.
bool checkAlpha(Compositor &c) {
    Layer layers[2];
    if (!background(c, layers[0])) return false;
    auto &top = layers[1];
    top.input = c.solid(76, 106, 182);
    top.source = top.destination = c.canvas();
    Picture mixed, read;
    if (!top.input || !top.prepare(c, top.input, false, 128) || !mixed.draw(c, layers, 2)) return false;
    read.frame = av_frame_alloc();
    if (!read.frame) return false;
    read.frame->format = AV_PIX_FMT_NV12;
    return av_hwframe_transfer_data(read.frame, mixed.frame, 0) >= 0 &&
        read.frame->format == AV_PIX_FMT_NV12 && read.frame->data[0] && read.frame->data[1] &&
        std::abs(read.frame->data[0][0] - 46) <= 2 &&
        std::abs(read.frame->data[1][0] - 117) <= 2 &&
        std::abs(read.frame->data[1][1] - 155) <= 2;
}

// A driver may accept 10-bit surfaces but silently blend at 8 bits, or
// clear the base outside the top layer. Verify both planes once per context.
bool checkP010(Compositor &c, bool scale = false) {
    if (c.width < 4) return false;
    Layer layers[2];
    layers[0].input = c.solid(301, 421, 731);
    layers[1].input = c.solid(705, 677, 317);
    layers[0].source = layers[0].destination = c.canvas();
    const auto half = uint16_t(c.width / 2 & ~1);
    layers[1].source = {0, 0, scale ? uint16_t(c.width) : half, uint16_t(c.height)};
    layers[1].destination = {int16_t(c.width - half), 0, half, uint16_t(c.height)};
    Picture mixed, read;
    for (int i = 0; i < 2; ++i)
        if (!layers[i].input || !layers[i].prepare(c, layers[i].input, !i)) return false;
    if (!mixed.draw(c, layers, 2) || !(read.frame = av_frame_alloc())) return false;
    read.frame->format = AV_PIX_FMT_P010LE;
    if (av_hwframe_transfer_data(read.frame, mixed.frame, 0) < 0 || read.frame->format != AV_PIX_FMT_P010LE ||
        !read.frame->data[0] || !read.frame->data[1] ||
        read.frame->linesize[0] < c.width * 2 || read.frame->linesize[1] < c.width * 2) return false;
    auto matches = [&](int x, int y, int u, int v) {
        auto *luma = reinterpret_cast<uint16_t *>(read.frame->data[0]);
        auto *uv = reinterpret_cast<uint16_t *>(read.frame->data[1]);
        return luma[x] == y << 6 && uv[x] == u << 6 && uv[x + 1] == v << 6;
    };
    return matches(0, 301, 421, 731) && matches(c.width - 2, 705, 677, 317);
}

// Preserve the original scale and chroma phase. An odd or fractional
// source boundary requires a separate scaling pass, never a rounded crop.
bool clip(const Compositor &c, const Layout &l, const int *r, Layer &layer) {
    int left = std::max(0, r[0]), top = std::max(0, r[1]);
    int right = std::min(c.width, r[0] + r[2]), bottom = std::min(c.height, r[1] + r[3]);
    if (left >= right || top >= bottom) return false;
    int x = (left - r[0]) * int(l.width), y = (top - r[1]) * int(l.height);
    int w = (right - left) * int(l.width), h = (bottom - top) * int(l.height);
    if (x % (2 * r[2]) || w % (2 * r[2]) || y % (2 * r[3]) || h % (2 * r[3])) return false;
    layer.source = {int16_t(x / r[2]), int16_t(y / r[3]), uint16_t(w / r[2]), uint16_t(h / r[3])};
    layer.destination = {int16_t(left), int16_t(top), uint16_t(right - left), uint16_t(bottom - top)};
    return true;
}

// Scale the entire image on the compositor's GPU before cropping in canvas
// pixels. The destination is even, so its visible source is now even too.
bool scaleForClip(Compositor &c, const Layout &l, const int *r, Layer &layer) {
    auto &scaler = c.scaler;
    if (!scaler || scaler->width != r[2] || scaler->height != r[3]) {
        auto *pool = reinterpret_cast<AVHWFramesContext *>(c.pool->data);
        scaler.reset(new(std::nothrow) Compositor);
        if (!scaler || !pool->device_ref || !scaler->open(r[2], r[3], pool->device_ref, c.hlg)) {
            scaler.reset();
            return false;
        }
    }
    Layer source;
    source.source = {0, 0, uint16_t(l.width), uint16_t(l.height)};
    source.destination = scaler->canvas();
    Picture scaled;
    if (!source.prepare(*scaler, layer.input, true) || !scaled.draw(*scaler, &source, 1)) return false;
    std::swap(scaled.frame, layer.input);
    Layout resized = l;
    resized.width = r[2];
    resized.height = r[3];
    return clip(c, resized, r, layer);
}

Image *normalize(Compositor &c, AVFrame *frame, bool bt709, bool full) {
    Layer layer;
    layer.source = layer.destination = c.canvas();
    layer.source.x = int16_t(frame->crop_left);
    layer.source.y = int16_t(frame->crop_top);
    return layer.prepare(c, frame, true, 255, bt709, full) ? submit(c, &layer, 1) : nullptr;
}

// Some drivers accept the request but silently copy NV12. Check one
// synthetic swatch against Nv12Color.ToLimitedBt601 before trusting them.
bool checkColor(Compositor &c, bool bt709, bool full) {
    auto *test = c.solid(76, 106, 182);
    if (!test) return false;
    auto *converted = normalize(c, test, bt709, full);
    av_frame_free(&test);
    if (!converted) return false;
    AVFrame *read = av_frame_alloc();
    if (read) read->format = AV_PIX_FMT_NV12;
    bool ok = read && av_hwframe_transfer_data(read, converted->frame, 0) >= 0 &&
              read->format == AV_PIX_FMT_NV12 && read->data[0] && read->data[1];
    if (ok) {
        const int y = full ? (bt709 ? 88 : 81) : (bt709 ? 84 : 76);
        const int u = full ? (bt709 ? 104 : 109) : (bt709 ? 100 : 106);
        const int v = full ? (bt709 ? 177 : 176) : (bt709 ? 183 : 182);
        ok = std::abs(read->data[0][0] - y) <= 2 && std::abs(read->data[1][0] - u) <= 2 &&
             std::abs(read->data[1][1] - v) <= 2;
    }
    av_frame_free(&read);
    converted->release();
    return ok;
}
}

SdrConverter::SdrConverter() noexcept = default;
SdrConverter::~SdrConverter() = default;

Image *SdrConverter::convert(AVFrame *s) noexcept {
    if (s->crop_left >= size_t(s->width) || s->crop_top >= size_t(s->height) ||
        s->crop_right >= size_t(s->width) - s->crop_left || s->crop_bottom >= size_t(s->height) - s->crop_top)
        return nullptr;
    int w = s->width - int(s->crop_left + s->crop_right);
    int h = s->height - int(s->crop_top + s->crop_bottom);
    if ((w | h) & 1) return nullptr;
    if (w != width || h != height) {
        width = w;
        height = h;
        verified = unsupported = 0;
        auto *frames = reinterpret_cast<AVHWFramesContext *>(s->hw_frames_ctx->data);
        processor.reset(new(std::nothrow) Compositor);
        if (!frames->device_ref || !processor || !processor->open(w, h, frames->device_ref))
            processor.reset();
    }
    if (!processor || processor->va != display(s->hw_frames_ctx)) return nullptr;
    const bool bt709 = s->colorspace == AVCOL_SPC_BT709, full = s->color_range == AVCOL_RANGE_JPEG;
    const unsigned mode = 1u << (int(bt709) + 2 * int(full));
    if (unsupported & mode) return nullptr;
    if (!(verified & mode)) {
        if (!checkColor(*processor, bt709, full)) {
            unsupported |= mode;
            return nullptr;
        }
        verified |= mode;
    }
    return normalize(*processor, s, bt709, full);
}
}

using namespace hkva;
extern "C" Compositor *hk_va_vpp_create(int width, int height) noexcept {
    std::unique_ptr<Compositor> c(new(std::nothrow) Compositor);
    return c && c->open(width, height) ? c.release() : nullptr;
}

extern "C" Compositor *hk_va_vpp_create_hlg(int width, int height) noexcept {
    std::unique_ptr<Compositor> c(new(std::nothrow) Compositor);
    return c && c->open(width, height, nullptr, true) && checkP010(*c) ? c.release() : nullptr;
}

extern "C" void hk_va_vpp_destroy(Compositor *c) noexcept { delete c; }

extern "C" int hk_va_vpp_max_layers() noexcept { return maxLayers; }

extern "C" Image *hk_va_vpp_compose(Compositor *c, int count, Image *const *images,
                                    const int *rects, Layout *layout) noexcept {
    if (!c || count < 1 || count > maxLayers || !images || !rects || !layout) return nullptr;
    for (int i = 0; i < count; ++i) {
        Image *image = images[i];
        const int *r = rects + i * 5;
        if (!image || !image->valid() || image->layout.p010() != c->hlg ||
            ((r[0] | r[1] | r[2] | r[3]) & 1) || r[0] < -8192 || r[0] > 8192 || r[1] < -8192 || r[1] > 8192 ||
            r[2] < 2 || r[2] > 8192 || r[3] < 2 || r[3] > 8192 || r[4] < 0 || r[4] > 255)
            return nullptr;
        // Only opaque BT.2020 rectangles are safe in signal space. Some
        // drivers preserve ten bits on copies but truncate during scaling.
        if (c->hlg) {
            if (r[4] != 255) return nullptr;
            if (r[2] != int(image->layout.width) || r[3] != int(image->layout.height)) {
                if (!c->testedScale) {
                    c->canScale = checkP010(*c, true);
                    c->testedScale = true;
                }
                if (!c->canScale) return nullptr;
            }
        }
        if (!r[4] || r[0] >= c->width || r[1] >= c->height || r[0] + r[2] <= 0 || r[1] + r[3] <= 0) continue;
        if (r[4] != 255) {
            if (c->alpha && !c->testedAlpha) {
                c->alpha = checkAlpha(*c);
                c->testedAlpha = true;
            }
            if (!c->alpha) return nullptr;
        }
    }
    Picture base;
    int index = 0;
    while (index < count) {
        const int start = index;
        Layer layers[batchSize];
        int used = 0;
        if (base.frame) {
            layers[0].source = layers[0].destination = c->canvas();
            if (!layers[0].prepare(*c, base.frame, true)) return nullptr;
            ++used;
        }
        for (; index < count && used < c->batchLimit; ++index) {
            auto *image = images[index];
            const int *r = rects + index * 5;
            if (!r[4] || r[0] >= c->width || r[1] >= c->height || r[0] + r[2] <= 0 || r[1] + r[3] <= 0) continue;
            if (!used && (r[4] != 255 || (c->hlg &&
                (r[0] > 0 || r[1] > 0 || r[0] + r[2] < c->width || r[1] + r[3] < c->height)))) {
                if (!background(*c, layers[0])) return nullptr;
                ++used;
            }
            auto &layer = layers[used];
            layer.input = av_frame_alloc();
            if (!layer.input || !attach(layer.input, c->pool, image, false)) return nullptr;
            const bool scale = !clip(*c, image->layout, r, layer);
            if (scale && !scaleForClip(*c, image->layout, r, layer)) return nullptr;
            if (!layer.prepare(*c, layer.input, used == 0, r[4])) return nullptr;
            ++used;
            // Bound full-resolution scratch storage even for 128 clipped layers.
            if (scale) { ++index; break; }
        }
        if (!used) {
            if (!background(*c, layers[0])) return nullptr;
            ++used;
        }
        if (!base.draw(*c, layers, used)) {
            // libva does not expose a maximum number of input surfaces.
            // Retry this batch with fewer inputs, retaining the last good base.
            if (used <= 2) return nullptr;
            c->batchLimit = std::max(2, used / 2);
            index = start;
        }
    }
    auto *image = exportFrame(base.frame, c->hlg);
    if (image) *layout = image->layout;
    return image;
}
#endif
