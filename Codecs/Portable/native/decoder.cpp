#ifndef HKVIDEO_HEVC_ONLY
#include <aom/aom_decoder.h>
#include <aom/aomdx.h>
#endif
#ifndef HKVIDEO_AV1_ONLY
#include <libde265/de265.h>
#endif
#include <memory>
#include <cstdint>

// AV1 and HEVC bridges can coexist in one process with different object
// layouts. Keep C++ methods private so the loader cannot coalesce them.
namespace {
struct Decoder {
#ifndef HKVIDEO_HEVC_ONLY
    aom_codec_ctx_t av{};
    aom_codec_iter_t iter = nullptr;
#endif
#ifndef HKVIDEO_AV1_ONLY
    de265_decoder_context* hevc = nullptr;
    bool hlg = false;
#endif
    bool more = false;
    ~Decoder() {
#ifndef HKVIDEO_AV1_ONLY
        if (hevc) de265_free_decoder(hevc);
#endif
#ifndef HKVIDEO_HEVC_ONLY
        if (av.iface) aom_codec_destroy(&av);
#endif
    }
};
}

static Decoder* open_decoder(int av1)
try {
    auto d = std::make_unique<Decoder>();
    if (av1) {
#ifdef HKVIDEO_HEVC_ONLY
        return nullptr;
#else
        aom_codec_dec_cfg_t config{};
        config.threads = 2;
        config.allow_lowbitdepth = 1;
        if (aom_codec_dec_init(&d->av, aom_codec_av1_dx(), &config, 0)) return nullptr;
#endif
    } else {
#ifdef HKVIDEO_AV1_ONLY
        return nullptr;
#else
        d->hevc = de265_new_decoder();
        if (!d->hevc) return nullptr;
#endif
    }
    return d.release();
} catch (...) { return nullptr; }

extern "C" Decoder* hk_video_decoder(int av1) { return open_decoder(av1); }

#ifndef HKVIDEO_AV1_ONLY
// A separate constructor lets clients detect older SDR-only bridges.
extern "C" Decoder* hk_video_hevc_hlg_decoder() {
    auto* d = open_decoder(0);
    if (d) d->hlg = true;
    return d;
}
#endif

extern "C" void hk_video_decoder_close(Decoder* d) { delete d; }

extern "C" int hk_video_push(Decoder* d, const uint8_t* src, int len, int64_t pts) {
#ifndef HKVIDEO_AV1_ONLY
    if (d->hevc) {
        auto result = len ? de265_push_data(d->hevc, src, len, pts, nullptr) : de265_flush_data(d->hevc);
        if (!de265_isOK(result)) return -1;
        // For HLG, let the DPB reorder B pictures until the next picture or drain.
        // end_of_frame would force immediate output in decode order.
        if (len && d->hlg) de265_push_end_of_NAL(d->hevc);
        else if (len) de265_push_end_of_frame(d->hevc);
        d->more = true;
        return 0;
    }
#endif

#ifdef HKVIDEO_HEVC_ONLY
    return -1;
#else
    static_assert(sizeof(void*) == sizeof(pts), "64-bit process required");
    d->iter = nullptr;
    return aom_codec_decode(&d->av, src, len, reinterpret_cast<void*>(pts));
#endif
}

struct Frame {
    const uint8_t* planes[3];
    int strides[3];
    int width, height, full, matrix;
    int64_t pts;
};

// Pointers are borrowed until the next decoder call.
extern "C" int hk_video_next(Decoder* d, Frame* f) {
#ifndef HKVIDEO_AV1_ONLY
    if (d->hevc) {
        auto* c = d->hevc;
        while (true) {
            if (auto* img = de265_get_next_picture(c)) {
                if (de265_get_chroma_format(img) != de265_chroma_420) return -1;
                if (d->hlg) {
                    // libde265 1.0.15 maps HLG (18) to unspecified (2).
                    // The managed decoder verifies the original SPS before submission.
                    int transfer = de265_get_image_transfer_characteristics(img);
                    if (de265_get_image_full_range_flag(img) != 0 ||
                        de265_get_image_colour_primaries(img) != 9 ||
                        (transfer != 18 && transfer != 2) ||
                        de265_get_image_matrix_coefficients(img) != 9) return -1;
                }
                for (int i = 0; i < 3; i++) {
                    if (de265_get_bits_per_pixel(img, i) != (d->hlg ? 10 : 8)) return -1;
                    f->planes[i] = de265_get_image_plane(img, i, &f->strides[i]);
                }
                f->width = de265_get_image_width(img, 0);
                f->height = de265_get_image_height(img, 0);
                f->full = de265_get_image_full_range_flag(img) == 1;
                f->matrix = de265_get_image_matrix_coefficients(img);
                f->pts = de265_get_image_PTS(img);
                return 1;
            }
            if (!d->more) return 0;
            int more = 0;
            auto result = de265_decode(c, &more);
            if (!de265_isOK(result) && result != DE265_ERROR_WAITING_FOR_INPUT_DATA &&
                result != DE265_ERROR_IMAGE_BUFFER_FULL) return -1;
            d->more = more && result != DE265_ERROR_WAITING_FOR_INPUT_DATA;
            if (result == DE265_ERROR_IMAGE_BUFFER_FULL && !de265_peek_next_picture(c)) return -1;
        }
    }
#endif

#ifdef HKVIDEO_HEVC_ONLY
    return -1;
#else
    auto* img = aom_codec_get_frame(&d->av, &d->iter);
    if (!img) return 0;
    if (img->fmt != AOM_IMG_FMT_I420 || img->bit_depth != 8 || img->monochrome) return -1;
    for (int i = 0; i < 3; i++) {
        f->planes[i] = img->planes[i];
        f->strides[i] = img->stride[i];
    }
    f->width = img->d_w;
    f->height = img->d_h;
    f->full = img->range == AOM_CR_FULL_RANGE;
    f->matrix = img->mc;
    f->pts = reinterpret_cast<int64_t>(img->user_priv);
    return 1;
#endif
}
