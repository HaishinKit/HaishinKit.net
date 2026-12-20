#include "../render_node.h"
#include "surface.h"
#include <cstdint>
#include <cstring>
#include <memory>

extern "C" {
#include <libavcodec/avcodec.h>
#include <libavutil/hwcontext_vaapi.h>
}

namespace {
struct Frame {
    const uint8_t *y, *uv;
    int yStride, uvStride, width, height, full, matrix;
    int64_t pts;
};

// Checking for a render node or a generic VA device alone doesn't establish
// that the requested codec, profile and bit depth can decode on this driver.
bool supports(VADisplay display, VAProfile profile, bool hlg = false) {
    VAConfigAttrib format{VAConfigAttribRTFormat, VA_RT_FORMAT_YUV420};
    if (hlg) {
#ifdef VA_RT_FORMAT_YUV420_10
        format.value = VA_RT_FORMAT_YUV420_10;
#else
        format.value = VA_RT_FORMAT_YUV420_10BPP;
#endif
    }
    VAConfigID config = VA_INVALID_ID;
    if (vaCreateConfig(display, profile, VAEntrypointVLD, &format, 1, &config) != VA_STATUS_SUCCESS)
        return false;
    vaDestroyConfig(display, config);
    return true;
}

bool supportsCodec(VADisplay display, int codec, bool hlg) {
    switch (codec) {
    case 0: return !hlg && (supports(display, VAProfileH264High) || supports(display, VAProfileH264Main) ||
                            supports(display, VAProfileH264ConstrainedBaseline));
    case 1: return supports(display, hlg ? VAProfileHEVCMain10 : VAProfileHEVCMain, hlg);
#if VA_CHECK_VERSION(1, 8, 0)
    case 2: return supports(display, VAProfileAV1Profile0, hlg);
#endif
    default: return false;
    }
}

bool hasVaapi(const AVCodec *codec) {
    for (int i = 0; const auto *hw = avcodec_get_hw_config(codec, i); ++i) {
        if (hw->pix_fmt == AV_PIX_FMT_VAAPI && hw->device_type == AV_HWDEVICE_TYPE_VAAPI &&
            (hw->methods & AV_CODEC_HW_CONFIG_METHOD_HW_DEVICE_CTX))
            return true;
    }
    return false;
}

// libavcodec may call this again without VAAPI if hardware setup failed.
// Never return a software format, including during a resolution change.
AVPixelFormat selectFormat(AVCodecContext *context, const AVPixelFormat *formats) {
    if (context->coded_width > 8192 || context->coded_height > 8192) return AV_PIX_FMT_NONE;
    for (; *formats != AV_PIX_FMT_NONE; ++formats)
        if (*formats == AV_PIX_FMT_VAAPI) return *formats;
    return AV_PIX_FMT_NONE;
}

struct Decoder {
    AVCodecContext *context = nullptr;
    AVPacket *packet = av_packet_alloc();
    AVFrame *surface = av_frame_alloc();
    AVFrame *download = av_frame_alloc();
    bool hlg = false;
    int exportSlots = 16;
    std::shared_ptr<void> slots;
#ifdef VA_SURFACE_ATTRIB_MEM_TYPE_DRM_PRIME_2
    hkva::SdrConverter converter;
#endif

    ~Decoder() {
        av_packet_free(&packet);
        av_frame_free(&surface);
        av_frame_free(&download);
        avcodec_free_context(&context);
    }

    bool start(int codec, bool requestHlg, bool exportImages) {
        hlg = requestHlg;
        if (!packet || !surface || !download || codec < 0 || codec > 2 || (hlg && codec == 0)) return false;
        // The default AV1 decoder may be dav1d, which has no VA-API hwaccel.
        const char *names[] = {"h264", "hevc", "av1"};
        const auto *implementation = avcodec_find_decoder_by_name(names[codec]);
        if (!implementation || !hasVaapi(implementation)) return false;
        context = avcodec_alloc_context3(implementation);
        if (!context || av_hwdevice_ctx_create(&context->hw_device_ctx, AV_HWDEVICE_TYPE_VAAPI,
                                               hkva::renderNode().path, nullptr, 0) < 0)
            return false;
        const auto *device = reinterpret_cast<AVHWDeviceContext *>(context->hw_device_ctx->data);
        const auto *va = static_cast<const AVVAAPIDeviceContext *>(device->hwctx);
        if (!supportsCodec(va->display, codec, hlg)) return false;
        if (exportImages) {
            // Fixed VA pools otherwise only guarantee one extra output frame.
            context->extra_hw_frames = exportSlots;
            slots = std::make_shared<int>(0);
        }
        context->get_format = selectFormat;
        context->pkt_timebase = {1, 10000000};
        context->thread_count = 1;
        context->max_pixels = 8192 * 8192;
        context->apply_cropping = 0; // apply all four offsets after the hardware download
        return avcodec_open2(context, implementation, nullptr) == 0;
    }

    bool valid() const {
        const auto &s = *surface;
        if (s.format != AV_PIX_FMT_VAAPI || !s.hw_frames_ctx || s.pts == AV_NOPTS_VALUE ||
            s.width < 2 || s.height < 2 || s.width > 8192 || s.height > 8192 ||
            s.decode_error_flags || (s.flags & AV_FRAME_FLAG_CORRUPT) ||
#ifdef AV_FRAME_FLAG_INTERLACED
            (s.flags & AV_FRAME_FLAG_INTERLACED) ||
#else
            s.interlaced_frame ||
#endif
            ((s.crop_top | s.crop_left) & 1))
            return false;
        if (hlg) {
            if (s.color_range != AVCOL_RANGE_MPEG || s.color_primaries != AVCOL_PRI_BT2020 ||
                s.color_trc != AVCOL_TRC_ARIB_STD_B67 || s.colorspace != AVCOL_SPC_BT2020_NCL)
                return false;
        } else if ((s.colorspace != AVCOL_SPC_BT709 && s.colorspace != AVCOL_SPC_UNSPECIFIED &&
                    s.colorspace != AVCOL_SPC_BT470BG && s.colorspace != AVCOL_SPC_SMPTE170M) ||
                   s.color_trc == AVCOL_TRC_SMPTE2084 || s.color_trc == AVCOL_TRC_ARIB_STD_B67)
            return false;
        const auto *frames = reinterpret_cast<AVHWFramesContext *>(s.hw_frames_ctx->data);
        const auto format = hlg ? AV_PIX_FMT_P010LE : AV_PIX_FMT_NV12;
        return frames->sw_format == format;
    }

    bool copy(Frame &out) {
        if (!valid()) return false;
        const auto &s = *surface;
        const auto format = hlg ? AV_PIX_FMT_P010LE : AV_PIX_FMT_NV12;
        download->format = format;
        if (av_hwframe_transfer_data(download, surface, 0) < 0) return false;
        auto &d = *download;
        d.crop_top = s.crop_top;
        d.crop_left = s.crop_left;
        d.crop_right = s.crop_right;
        d.crop_bottom = s.crop_bottom;
        if (d.format != format || av_frame_apply_cropping(download, AV_FRAME_CROP_UNALIGNED) < 0 ||
            ((d.width | d.height) & 1) || d.width < 2 || d.height < 2 || d.width > 8192 || d.height > 8192 ||
            !d.data[0] || !d.data[1])
            return false;
        const int rowBytes = d.width * (hlg ? 2 : 1);
        if (d.linesize[0] < rowBytes || d.linesize[1] < rowBytes) return false;
        out = {d.data[0], d.data[1], d.linesize[0], d.linesize[1], d.width, d.height,
               s.color_range == AVCOL_RANGE_JPEG, s.colorspace, s.pts};
        return true;
    }
};
}

static Decoder *openDecoder(int codec, bool hlg, bool exportImages = false, int slots = 16) noexcept {
    try {
        auto decoder = std::make_unique<Decoder>();
        decoder->exportSlots = slots;
        return decoder->start(codec, hlg, exportImages) ? decoder.release() : nullptr;
    } catch (...) { return nullptr; }
}

extern "C" Decoder *hk_va_decoder_create(int codec) noexcept { return openDecoder(codec, false); }
extern "C" Decoder *hk_va_decoder_create_hlg(int codec) noexcept { return openDecoder(codec, true); }

extern "C" void hk_va_decoder_destroy(Decoder *decoder) noexcept { delete decoder; }

extern "C" int hk_va_decoder_push(Decoder *decoder, const uint8_t *input, int size,
                                  int64_t pts, int64_t dts) noexcept {
    if (size == 0) return avcodec_send_packet(decoder->context, nullptr);
    auto *packet = decoder->packet;
    // The input is borrowed and need not have AV_INPUT_BUFFER_PADDING_SIZE trailing zeros.
    if (!input || size < 0 || av_new_packet(packet, size) < 0) return -1;
    std::memcpy(packet->data, input, size);
    packet->pts = pts;
    packet->dts = dts;
    const int result = avcodec_send_packet(decoder->context, packet);
    av_packet_unref(packet);
    return result;
}

// Downloaded pointers are borrowed until the next receive or decoder destruction.
extern "C" int hk_va_decoder_next(Decoder *decoder, Frame *frame) noexcept {
    av_frame_unref(decoder->download);
    const int result = avcodec_receive_frame(decoder->context, decoder->surface);
    if (result == AVERROR(EAGAIN) || result == AVERROR_EOF) return 0;
    if (result < 0) return -1;
    const bool ok = decoder->copy(*frame);
    av_frame_unref(decoder->surface);
    return ok ? 1 : -1;
}

#ifdef VA_SURFACE_ATTRIB_MEM_TYPE_DRM_PRIME_2
extern "C" Decoder *hk_va_decoder_create_surface(int codec, int hlg) noexcept {
    return openDecoder(codec, hlg != 0, true);
}

// Playback may hold 20 frames across the 300 ms startup window. Reserve four
// additional export slots for queued encoders. Strict GPU sessions keep 16.
extern "C" Decoder *hk_va_decoder_create_playback(int codec) noexcept {
    return openDecoder(codec, false, true, 24);
}

extern "C" Decoder *hk_va_decoder_create_playback_hlg(int codec) noexcept {
    return openDecoder(codec, true, true, 24);
}

// Return 1 for a retained GPU image, 2 for borrowed CPU planes of that same
// decoded frame. Pure GPU callers pass no fallback and never download.
extern "C" int hk_va_decoder_next_surface(Decoder *decoder, hkva::Image **image,
                                         hkva::Layout *layout, int64_t *pts, Frame *fallback) noexcept {
    *image = nullptr;
    av_frame_unref(decoder->download);
    AVFrame *s = decoder->surface;
    const int result = avcodec_receive_frame(decoder->context, s);
    if (result == AVERROR(EAGAIN) || result == AVERROR_EOF) return 0;
    if (result < 0) return -1;
    // Never relabel unconverted planes or change the strict GPU contract.
    // Playback can normalize the original decoder surface using the same
    // VADisplay, then fall back to its CPU planes without a second receive.
    if (decoder->slots && decoder->slots.use_count() <= decoder->exportSlots && decoder->valid()) {
        if (!decoder->hlg && (s->colorspace == AVCOL_SPC_BT709 || s->color_range == AVCOL_RANGE_JPEG)) {
            if (fallback) *image = decoder->converter.convert(s);
        } else {
            *image = hkva::exportFrame(s, decoder->hlg);
            // Unsupported exports or nonzero crop origins can prevent direct
            // delivery. Try a local VPP copy of the same SDR surface.
            if (!*image && fallback && !decoder->hlg) *image = decoder->converter.convert(s);
        }
    }
    *pts = s->pts;
    if (*image) {
        (*image)->decoderSlot = decoder->slots;
        *layout = (*image)->layout;
    }
    const bool copied = !*image && fallback && decoder->copy(*fallback);
    av_frame_unref(s);
    return *image ? 1 : copied ? 2 : -1;
}
#endif
