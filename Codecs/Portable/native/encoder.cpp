#include <aom/aomcx.h>
#include <cstdint>
#include <memory>
#include <vector>
#include <cstring>

namespace {
struct Encoder {
    aom_codec_ctx_t av{};
    aom_codec_enc_cfg_t cfg{};
    aom_image_t image{};
    int w, h;
    uint8_t* plane(int index) {
        const int size = w * h;
        return pixels.data() + (index == 0 ? 0 : index == 1 ? size : size + size / 4);
    }
    int64_t index = 0;
    std::vector<uint8_t> pixels;
    ~Encoder() {
        if (av.iface) aom_codec_destroy(&av);
    }
};
}

extern "C" Encoder* hk_video_encoder(int av1, int w, int h, int fps, int kbps, int gop)
try {
    if (!av1 || w < 64 || h < 64 || w > 4096 || h > 4096 || ((w | h) & 1) ||
        fps < 1 || fps > 240 || kbps < 1 || gop < 1) return nullptr;
    auto e = std::make_unique<Encoder>();
    e->w = w;
    e->h = h;
    e->pixels.resize(w * h * 3 / 2);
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
    return e.release();
} catch (...) { return nullptr; }

extern "C" void hk_video_encoder_close(Encoder* e) { delete e; }

extern "C" int hk_video_bitrate(Encoder* e, int kbps) {
    if (kbps < 1) return -1;
    auto next = e->cfg;
    next.rc_target_bitrate = kbps;
    if (aom_codec_enc_config_set(&e->av, &next)) return -1;
    e->cfg = next;
    return 0;
}

static void copy_frame(Encoder* e, const uint8_t* src) {
    int size = e->w * e->h;
    std::memcpy(e->pixels.data(), src, size);
    for (int i = 0; i < size / 4; i++) {
        e->plane(1)[i] = src[size + i*2];
        e->plane(2)[i] = src[size + i*2 + 1];
    }
}

extern "C" int hk_video_encode(Encoder* e, const uint8_t* src, int bytes, int force,
                               const uint8_t** output, int* key)
try {
    if (!src || bytes != static_cast<int>(e->pixels.size())) return -1;
    copy_frame(e, src);
    *key = 0;
    if (aom_codec_encode(&e->av, &e->image, e->index++, 1, force ? AOM_EFLAG_FORCE_KF : 0)) return -1;
    aom_codec_iter_t iter = nullptr;
    while (auto* p = aom_codec_get_cx_data(&e->av, &iter)) {
        if (p->kind != AOM_CODEC_CX_FRAME_PKT) continue;
        *output = static_cast<const uint8_t*>(p->data.frame.buf);
        *key = (p->data.frame.flags & AOM_FRAME_IS_KEY) != 0;
        return static_cast<int>(p->data.frame.sz);
    }
    return -1;
} catch (...) { return -1; }
