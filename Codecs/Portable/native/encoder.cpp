#ifndef HKVIDEO_HEVC_ONLY
#include <aom/aomcx.h>
#endif
#ifndef HKVIDEO_AV1_ONLY
#include <x265.h>
#endif
#include <cstdint>
#include <memory>
#include <vector>
#include <cstring>
#include <climits>

// AV1 and HEVC bridges can coexist in one process with different object
// layouts. Keep C++ methods private so the loader cannot coalesce them.
namespace {
struct Encoder {
#ifndef HKVIDEO_HEVC_ONLY
    aom_codec_ctx_t av{};
    aom_codec_enc_cfg_t cfg{};
    aom_image_t image{};
#endif
#ifndef HKVIDEO_AV1_ONLY
    const x265_api* api = nullptr;
    x265_encoder* hevc = nullptr;
    bool allIntra = false;
#endif
    int w, h;
    bool hlg;
    uint8_t* plane(int index) {
        const int size = w * h * (hlg ? 2 : 1);
        return pixels.data() + (index == 0 ? 0 : index == 1 ? size : size + size / 4);
    }
    int64_t index = 0;
    std::vector<uint8_t> pixels, packet;
    ~Encoder() {
#ifndef HKVIDEO_AV1_ONLY
        if (hevc) api->encoder_close(hevc);
#endif
#ifndef HKVIDEO_HEVC_ONLY
        if (av.iface) aom_codec_destroy(&av);
#endif
    }
};
}

static Encoder* open_encoder(bool av1, bool hlg, int w, int h, int fps, int kbps, int gop, int bframes = 0)
try {
    if (w < 64 || h < 64 || w > 4096 || h > 4096 || ((w | h) & 1) ||
        fps < 1 || fps > 240 || kbps < 1 || gop < 1) return nullptr;
    auto e = std::make_unique<Encoder>();
    e->hlg = hlg;
    e->w = w;
    e->h = h;
    e->pixels.resize(hlg ? w * h * 3 : w * h * 3 / 2);
    if (av1) {
#ifdef HKVIDEO_HEVC_ONLY
        return nullptr;
#else
        if (!aom_img_wrap(&e->image, AOM_IMG_FMT_I420, w, h, 1, e->pixels.data())) return nullptr;
        auto& c = e->cfg;
        auto* codec = aom_codec_av1_cx();
        if (aom_codec_enc_config_default(codec, &c, AOM_USAGE_REALTIME)) return nullptr;
        c.g_w = w;
        c.g_h = h;
        c.g_timebase = {1, fps};
        c.g_threads = 2;
        c.g_lag_in_frames = 0;
        c.kf_max_dist = gop;
        c.rc_end_usage = AOM_CBR;
        c.rc_target_bitrate = kbps;
        c.rc_dropframe_thresh = 0;
        if (aom_codec_enc_init(&e->av, codec, &c, 0) ||
            aom_codec_control(&e->av, AOME_SET_CPUUSED, 9)) return nullptr;
#endif
    } else {
#ifdef HKVIDEO_AV1_ONLY
        return nullptr;
#else
        // Use the same bit-depth-specific API for every operation on this encoder.
        auto* api = e->api = x265_api_get(hlg ? 10 : 0);
        if (!api || api->sizeof_param != sizeof(x265_param) || api->sizeof_picture != sizeof(x265_picture) ||
            (hlg && api->bit_depth != 10)) return nullptr;
        std::unique_ptr<x265_param, decltype(api->param_free)> params(api->param_alloc(), api->param_free);
        if (!params || api->param_default_preset(params.get(), "ultrafast", "zerolatency")) return nullptr;
        auto& p = *params;
        if (hlg) {
            p.internalBitDepth = p.sourceBitDepth = 10;
            p.internalCsp = X265_CSP_I420;
            p.vui.bEnableVideoSignalTypePresentFlag = 1;
            p.vui.bEnableVideoFullRangeFlag = 0;
            p.vui.bEnableColorDescriptionPresentFlag = 1;
            p.vui.colorPrimaries = p.vui.matrixCoeffs = 9; // BT.2020, non-constant luminance
            p.vui.transferCharacteristics = 18; // ARIB STD-B67 (HLG)
            if (api->param_apply_profile(&p, "main10")) return nullptr;
        }
        p.sourceWidth = w;
        p.sourceHeight = h;
        p.fpsNum = fps;
        p.fpsDenom = 1;
        // keyint=1 makes x265 signal the Range Extensions profile. Force each
        // picture to IDR instead so even all-intra HLG stays Main10.
        e->allIntra = hlg && gop == 1;
        p.keyframeMax = e->allIntra ? 2 : gop;
        p.bOpenGOP = 0;
        if (bframes) {
            p.bframes = bframes;
            p.bFrameAdaptive = 0; // Fixed B-frame runs, truncated at IDR and drain.
            p.bBPyramid = 0;
            p.lookaheadDepth = bframes + 1;
        }
        p.bRepeatHeaders = p.bAnnexB = 1;
        p.rc.rateControlMode = X265_RC_ABR;
        p.rc.bitrate = kbps;
        if (api->param_parse(&p, "pools", "none")) return nullptr;
        p.frameNumThreads = 1;
        p.logLevel = X265_LOG_ERROR;
        e->hevc = api->encoder_open(&p);
        if (!e->hevc) return nullptr;
        if (bframes) {
            api->encoder_parameters(e->hevc, params.get());
            if (p.bframes != bframes) return nullptr;
        }
#endif
    }
    return e.release();
} catch (...) { return nullptr; }

extern "C" Encoder* hk_video_encoder(int av1, int w, int h, int fps, int kbps, int gop) {
    return open_encoder(av1 != 0, false, w, h, fps, kbps, gop);
}

#ifndef HKVIDEO_AV1_ONLY
extern "C" Encoder* hk_video_hevc_reordered_encoder(int w, int h, int fps, int kbps, int gop, int bframes) {
    if (bframes < 1 || bframes > 16 || gop < 2) return nullptr;
    return open_encoder(false, false, w, h, fps, kbps, gop, bframes);
}

// Separate entry point so an older SDR-only bridge cannot accept a P010 request.
extern "C" Encoder* hk_video_hevc_hlg_encoder(int w, int h, int fps, int kbps, int gop) {
    return open_encoder(false, true, w, h, fps, kbps, gop);
}
#endif

extern "C" void hk_video_encoder_close(Encoder* e) { delete e; }

extern "C" int hk_video_bitrate(Encoder* e, int kbps) {
    if (kbps < 1) return -1;
#ifndef HKVIDEO_AV1_ONLY
    if (e->hevc) {
        auto* api = e->api;
        std::unique_ptr<x265_param, decltype(api->param_free)> p(api->param_alloc(), api->param_free);
        if (!p) return -1;
        api->param_default(p.get());
        api->encoder_parameters(e->hevc, p.get());
        p->rc.bitrate = kbps;
        return api->encoder_reconfig(e->hevc, p.get());
    }
#endif

#ifdef HKVIDEO_HEVC_ONLY
    return -1;
#else
    auto next = e->cfg;
    next.rc_target_bitrate = kbps;
    if (aom_codec_enc_config_set(&e->av, &next)) return -1;
    e->cfg = next;
    return 0;
#endif
}

static void copy_frame(Encoder* e, const uint8_t* src) {
    int size = e->w * e->h;
    if (e->hlg) {
        // P010 has high-aligned 10-bit words and interleaved UV. x265 takes
        // low-aligned planar words. The caller's byte span may be unaligned.
        auto sample = [src](int i) {
            uint16_t word;
            std::memcpy(&word, src + 2 * i, sizeof(word));
            return static_cast<uint16_t>(word >> 6);
        };
        auto* y = reinterpret_cast<uint16_t*>(e->plane(0));
        auto* u = reinterpret_cast<uint16_t*>(e->plane(1));
        auto* v = reinterpret_cast<uint16_t*>(e->plane(2));
        for (int i = 0; i < size; i++) y[i] = sample(i);
        for (int i = 0; i < size / 4; i++) {
            u[i] = sample(size + i*2);
            v[i] = sample(size + i*2 + 1);
        }
    } else {
        std::memcpy(e->pixels.data(), src, size);
        for (int i = 0; i < size / 4; i++) {
            e->plane(1)[i] = src[size + i*2];
            e->plane(2)[i] = src[size + i*2 + 1];
        }
    }
}

static int encode(Encoder* e, const uint8_t* src, int bytes, int force, int64_t pts,
                  const uint8_t** output, int* key, int64_t* out_pts, int64_t* out_dts)
try {
    if (src) {
        if (bytes != static_cast<int>(e->pixels.size())) return -1;
        copy_frame(e, src);
    }
    *key = 0;
#ifndef HKVIDEO_AV1_ONLY
    if (e->hevc) {
        x265_picture pic{};
        pic.colorSpace = X265_CSP_I420;
        pic.bitDepth = e->hlg ? 10 : 8;
        pic.sliceType = (force || e->allIntra) ? X265_TYPE_IDR : X265_TYPE_AUTO;
        pic.pts = pts;
        for (int k = 0; k < 3; k++) {
            pic.planes[k] = e->plane(k);
            pic.stride[k] = (k == 0 ? e->w : e->w / 2) * (e->hlg ? 2 : 1);
        }
        x265_nal* nals = nullptr;
        uint32_t count = 0;
        x265_picture result{};
#if X265_BUILD >= 210 && X265_BUILD < 213
        // x265 4.0 takes an array of output pointers, including on non-reordered calls.
        // This bridge encodes one layer.
        x265_picture* outputPictures[] = { &result };
        auto outputPicture = outputPictures;
#else
        auto outputPicture = out_pts ? &result : nullptr;
#endif
        int status = e->api->encoder_encode(e->hevc, &nals, &count, src ? &pic : nullptr, outputPicture);
        if (status < 0) return -1;
        if (!status) return out_pts ? 0 : -1;
        if (out_pts) {
            *out_pts = result.pts;
            *out_dts = result.dts;
        }
        e->packet.clear();
        for (unsigned i = 0; i < count; i++) {
            auto& nal = nals[i];
            if (nal.type >= 16 && nal.type <= 21) *key = 1;
            e->packet.insert(e->packet.end(), nal.payload, nal.payload + nal.sizeBytes);
        }
        *output = e->packet.data();
        return static_cast<int>(e->packet.size());
    }
#endif

#ifndef HKVIDEO_HEVC_ONLY
    if (aom_codec_encode(&e->av, &e->image, pts, 1, force ? AOM_EFLAG_FORCE_KF : 0)) return -1;
    aom_codec_iter_t iter = nullptr;
    while (auto* p = aom_codec_get_cx_data(&e->av, &iter)) {
        if (p->kind != AOM_CODEC_CX_FRAME_PKT) continue;
        *output = static_cast<const uint8_t*>(p->data.frame.buf);
        *key = (p->data.frame.flags & AOM_FRAME_IS_KEY) != 0;
        return static_cast<int>(p->data.frame.sz);
    }
#endif
    return -1;
} catch (...) { return -1; }

extern "C" int hk_video_encode(Encoder* e, const uint8_t* src, int bytes, int force,
                               const uint8_t** output, int* key) {
    if (!src) return -1;
    return encode(e, src, bytes, force, e->index++, output, key, nullptr, nullptr);
}

#ifndef HKVIDEO_AV1_ONLY
// A null frame drains one packet. Zero means buffered input or end of drain.
extern "C" int hk_video_hevc_encode_reordered(Encoder* e, const uint8_t* src, int bytes, int force,
                                              int64_t pts, const uint8_t** output, int* key,
                                              int64_t* out_pts, int64_t* out_dts) {
    if (!e->hevc) return -1;
    return encode(e, src, bytes, force, pts, output, key, out_pts, out_dts);
}
#endif
