#include "../render_node.h"
#include "surface.h"
#include <cstdint>
#include <memory>
#include <new>
extern "C" {
#include <libavcodec/avcodec.h>
#include <libavutil/hwcontext.h>
#include <libavutil/opt.h>
}

namespace {
struct Encoder {
    AVCodecContext *context = nullptr;
    AVBufferRef *pool = nullptr;
    AVFrame *input = av_frame_alloc(), *surface = av_frame_alloc();
    AVPacket *packet = av_packet_alloc();
    bool draining = false;
#ifdef VA_SURFACE_ATTRIB_MEM_TYPE_DRM_PRIME_2
    hkva::Image *prepared = nullptr; // retained by the AVBuffer on surface
#endif

    ~Encoder() {
        av_packet_free(&packet);
        av_frame_free(&surface);
        av_frame_free(&input);
        avcodec_free_context(&context);
        av_buffer_unref(&pool);
    }

    bool open(int codecId, int width, int height, int fps, int bitrate, int gop,
              int profile, int level, int bFrames, bool hlg) {
        const bool av1 = codecId == 2;
        const auto *codec = avcodec_find_encoder_by_name(av1 ? "av1_vaapi" : codecId == 1 ? "hevc_vaapi" : "h264_vaapi");
        if (!codec || !input || !surface || !packet) return false;
        context = avcodec_alloc_context3(codec);
        if (!context) return false;

        AVBufferRef *device = nullptr;
        if (av_hwdevice_ctx_create(&device, AV_HWDEVICE_TYPE_VAAPI, hkva::renderNode().path, nullptr, 0) < 0)
            return false;
        pool = av_hwframe_ctx_alloc(device);
        av_buffer_unref(&device);
        if (!pool) return false;
        auto *frames = reinterpret_cast<AVHWFramesContext *>(pool->data);
        frames->format = AV_PIX_FMT_VAAPI;
        frames->sw_format = hlg ? AV_PIX_FMT_P010LE : AV_PIX_FMT_NV12;
        frames->width = width;
        frames->height = height;
        if (av_hwframe_ctx_init(pool) < 0) return false;

        // libavcodec owns its reference once assigned. Keep our own for uploads.
        AVBufferRef *codecPool = av_buffer_ref(pool);
        if (!codecPool) return false;
        context->hw_frames_ctx = codecPool;
        context->width = width;
        context->height = height;
        context->pix_fmt = AV_PIX_FMT_VAAPI;
        context->time_base = {1, 10000000}; // SDK TimeSpan ticks.
        context->framerate = {fps, 1};
        context->bit_rate = bitrate;
        context->rc_max_rate = bitrate;
        context->gop_size = gop;
        context->max_b_frames = bFrames;
        context->color_range = AVCOL_RANGE_MPEG;
        context->colorspace = hlg ? AVCOL_SPC_BT2020_NCL : AVCOL_SPC_SMPTE170M;
        if (hlg) {
            context->color_primaries = AVCOL_PRI_BT2020;
            context->color_trc = AVCOL_TRC_ARIB_STD_B67;
        }
        if (hlg && !av1) {
#ifdef AV_PROFILE_HEVC_MAIN_10
            profile = AV_PROFILE_HEVC_MAIN_10;
#else
            profile = FF_PROFILE_HEVC_MAIN_10;
#endif
        }
        context->flags |= AV_CODEC_FLAG_CLOSED_GOP;
        if (av1) {
            // AV1 Main (profile 0) covers both NV12 and P010. The input
            // hardware frame pool selects 8- vs 10-bit encoding.
            context->profile = 0;
        } else if (profile) {
            // VA-API exposes Constrained Baseline, whose SPS profile_idc is 66.
#ifdef AV_PROFILE_H264_CONSTRAINED_BASELINE
            context->profile = profile == 66 ? AV_PROFILE_H264_CONSTRAINED_BASELINE : profile;
#else
            context->profile = profile == 66 ? FF_PROFILE_H264_CONSTRAINED_BASELINE : profile;
#endif
        }
        if (level) context->level = level;
        if (av_opt_set(context->priv_data, "rc_mode", "CBR", 0) < 0) return false;
        // Older versions without async submission already encode synchronously.
        if (av_opt_find(context->priv_data, "async_depth", nullptr, 0, 0) &&
            av_opt_set_int(context->priv_data, "async_depth", 1, 0) < 0) return false;
        if (avcodec_open2(context, codec, nullptr) < 0) return false;
        if (av1) return context->profile == 0;
        return (!profile || (context->profile & 0xff) == profile) && (!level || context->level == level);
    }
};
}

static Encoder *openEncoder(int codec, int width, int height, int fps, int bitrate, int gop,
                            int profile, int level, int bFrames, bool hlg) noexcept {
    if (codec < 0 || codec > 2 || width < 16 || height < 16 || width > 8192 || height > 8192 ||
        ((width | height) & 1) || fps < 1 || fps > 240 || bitrate <= 0 || gop <= 0 ||
        bFrames < 0 || bFrames > 16 || (bFrames && (hlg || codec == 2 || gop < 3)) ||
        (codec != 0 && (profile || level)) || (codec == 0 && hlg)) return nullptr;
    std::unique_ptr<Encoder> encoder(new(std::nothrow) Encoder());
    if (!encoder || !encoder->open(codec, width, height, fps, bitrate, gop, profile, level, bFrames, hlg))
        return nullptr;
    return encoder.release();
}

extern "C" Encoder *hk_va_encoder_open(int codec, int width, int height, int fps, int bitrate,
                                        int gop, int profile, int level, int bFrames) noexcept {
    if (codec != 0 && codec != 1) return nullptr;
    return openEncoder(codec, width, height, fps, bitrate, gop, profile, level, bFrames, false);
}

extern "C" Encoder *hk_va_encoder_open_hevc_hlg(int width, int height, int fps, int bitrate, int gop) noexcept {
    return openEncoder(1, width, height, fps, bitrate, gop, 0, 0, 0, true);
}

// Separate entry point so an older bridge can never interpret AV1 as AVC or HEVC.
extern "C" Encoder *hk_va_encoder_open_av1(int width, int height, int fps, int bitrate, int gop, int hlg) noexcept {
    if (hlg != 0 && hlg != 1) return nullptr;
    return openEncoder(2, width, height, fps, bitrate, gop, 0, 0, 0, hlg != 0);
}

// Input memory is borrowed until upload completes. The hardware frame is
// reference-counted by libavcodec while its B-frame queue needs the surface.
extern "C" int hk_va_encoder_send(Encoder *e, uint8_t *pixels, int size, int64_t pts, int force) noexcept {
    if (!e || e->draining) return -1;
#ifdef VA_SURFACE_ATTRIB_MEM_TYPE_DRM_PRIME_2
    if (e->prepared) { av_frame_unref(e->surface); e->prepared = nullptr; }
#endif
    auto *ctx = e->context;
    if (!pixels) {
        e->draining = true;
        return avcodec_send_frame(ctx, nullptr);
    }
    const auto format = reinterpret_cast<AVHWFramesContext *>(e->pool->data)->sw_format;
    const int stride = format == AV_PIX_FMT_P010LE ? 2 * ctx->width : ctx->width;
    if (size != stride * ctx->height * 3 / 2) return -1;
    auto *frame = e->input;
    frame->format = format;
    frame->width = ctx->width;
    frame->height = ctx->height;
    frame->linesize[0] = frame->linesize[1] = stride;
    frame->data[0] = pixels;
    frame->data[1] = pixels + stride * ctx->height;
    int result = av_hwframe_get_buffer(e->pool, e->surface, 0);
    if (result >= 0) result = av_hwframe_transfer_data(e->surface, frame, 0);
    av_frame_unref(frame);
    if (result >= 0) {
        e->surface->pts = pts;
        e->surface->pict_type = force ? AV_PICTURE_TYPE_I : AV_PICTURE_TYPE_NONE;
        result = avcodec_send_frame(ctx, e->surface);
    }
    av_frame_unref(e->surface);
    return result;
}

// Packet data remains owned by this session until the next receive or close.
extern "C" int hk_va_encoder_receive(Encoder *e, const uint8_t **data, int64_t *pts, int *key) noexcept {
    if (!e || !data || !pts || !key) return -1;
    av_packet_unref(e->packet);
    int result = avcodec_receive_packet(e->context, e->packet);
    if (result == (e->draining ? AVERROR_EOF : AVERROR(EAGAIN))) return 0;
    if (result < 0 || !e->packet->data || e->packet->size <= 0) return -1;
    *data = e->packet->data;
    *pts = e->packet->pts;
    *key = !!(e->packet->flags & AV_PKT_FLAG_KEY);
    return e->packet->size;
}

extern "C" void hk_va_encoder_close(Encoder *e) noexcept { delete e; }

#ifdef VA_SURFACE_ATTRIB_MEM_TYPE_DRM_PRIME_2
// Probing never submits the image. The caller can still send a CPU copy
// if the driver rejects the exported modifier or geometry.
extern "C" int hk_va_encoder_prepare_gpu(Encoder *e, hkva::Image *image) noexcept {
    if (!e || !image || e->draining) return -1;
    if (e->prepared == image) return 0;
    e->prepared = nullptr;
    av_frame_unref(e->surface);
    const auto &l = image->layout;
    const auto *frames = reinterpret_cast<AVHWFramesContext *>(e->pool->data);
    if (int(l.width) != e->context->width || int(l.height) != e->context->height ||
        frames->sw_format != (l.p010() ? AV_PIX_FMT_P010LE : AV_PIX_FMT_NV12)) return -1;
    if (!hkva::attach(e->surface, e->pool, image, true)) {
        av_frame_unref(e->surface);
        return -1;
    }
    e->prepared = image;
    return 0;
}

extern "C" int hk_va_encoder_send_gpu(Encoder *e, hkva::Image *image, int64_t pts, int force) noexcept {
    if (!e || !image || e->prepared != image || e->draining) return -1;
    e->prepared = nullptr;
    e->surface->pts = pts;
    e->surface->pict_type = force ? AV_PICTURE_TYPE_I : AV_PICTURE_TYPE_NONE;
    int result = avcodec_send_frame(e->context, e->surface);
    av_frame_unref(e->surface);
    return result;
}
#endif
