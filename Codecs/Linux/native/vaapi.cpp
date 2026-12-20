#include "../render_node.h"

extern "C" int hk_va_select_render_node(int number) noexcept {
    return number >= 128 && hkva::renderNode(number).number == number ? 0 : -1;
}

#include "encoder.h"
#include <va/va.h>
#include <va/va_drm.h>
#include <va/va_enc_h264.h>
#include <fcntl.h>
#include <unistd.h>
#include <cstring>
#include <memory>

namespace {
// H.264 Annex A, Level 5.2. Dimensions here include the coded macroblock padding.
constexpr bool fitsLevel52(int width, int height, int fps) {
    const int64_t blocks = int64_t(width / 16) * (height / 16);
    return blocks <= 36864 && blocks * fps <= 2073600;
}
static_assert(fitsLevel52(3840, 2160, 60));
static_assert(!fitsLevel52(3840, 2160, 120));
static_assert(!fitsLevel52(4096, 4096, 1));

struct VaEncoder final : Encoder {
    using Encoder::Encoder;
    int fd = -1;
    VADisplay display = nullptr;
    VAConfigID config = VA_INVALID_ID;
    VAContextID ctx = VA_INVALID_ID;
    VABufferID coded = VA_INVALID_ID;
    VASurfaceID surfaces[3] = {VA_INVALID_ID, VA_INVALID_ID, VA_INVALID_ID};
    VAImage image{};
    bool initialized = false, allocated = false, haveImage = false;
    int width = (s.width + 15) & ~15;
    int height = (s.height + 15) & ~15;
    int frame = 0, next = 1;
    uint16_t idr = 0;
    VAPictureH264 previous{};

    ~VaEncoder() override {
        if (haveImage) vaDestroyImage(display, image.image_id);
        if (coded != VA_INVALID_ID) vaDestroyBuffer(display, coded);
        if (ctx != VA_INVALID_ID) vaDestroyContext(display, ctx);
        if (allocated) vaDestroySurfaces(display, surfaces, 3);
        if (config != VA_INVALID_ID) vaDestroyConfig(display, config);
        if (initialized) vaTerminate(display);
        if (fd >= 0) close(fd);
    }

    bool start() {
        if (s.gop > 32768 || width > 4096 || height > 4096 || !fitsLevel52(width, height, s.fps)) return false;
        fd = open(hkva::renderNode().path, O_RDWR | O_CLOEXEC);
        if (fd < 0 || !(display = vaGetDisplayDRM(fd))) return false;
        int major, minor;
        if (vaInitialize(display, &major, &minor)) return false;
        initialized = true;

        // Ask the driver to generate Annex B headers from the encode parameters.
        VAConfigAttrib attrs[] = {{VAConfigAttribRTFormat, VA_RT_FORMAT_YUV420},
                                  {VAConfigAttribRateControl, VA_RC_CBR},
                                  {VAConfigAttribEncPackedHeaders, VA_ENC_PACKED_HEADER_NONE}};
        for (auto entry : {VAEntrypointEncSlice, VAEntrypointEncSliceLP}) {
            if (!vaCreateConfig(display, VAProfileH264High, entry, attrs, 3, &config)) break;
            config = VA_INVALID_ID;
        }
        if (config == VA_INVALID_ID ||
            vaCreateSurfaces(display, VA_RT_FORMAT_YUV420, width, height, surfaces, 3, nullptr, 0))
            return false;
        allocated = true;
        if (vaCreateContext(display, config, width, height, VA_PROGRESSIVE, surfaces, 3, &ctx) ||
            vaCreateBuffer(display, ctx, VAEncCodedBufferType, width * height * 3 + 65536,
                           1, nullptr, &coded)) return false;
        VAImageFormat format{};
        format.fourcc = VA_FOURCC_NV12;
        format.byte_order = VA_LSB_FIRST;
        format.bits_per_pixel = 12;
        haveImage = !vaCreateImage(display, &format, width, height, &image);
        return haveImage && image.num_planes == 2;
    }

    bool upload(const uint8_t *pixels) {
        void *mapping;
        if (vaMapBuffer(display, image.buf, &mapping)) return false;
        std::memset(mapping, 0, image.data_size);
        for (int plane = 0; plane < 2; ++plane) {
            auto dst = static_cast<uint8_t *>(mapping) + image.offsets[plane];
            for (int row = 0; row < (s.height >> plane); ++row) {
                std::memcpy(dst + row * image.pitches[plane], pixels, s.width);
                pixels += s.width;
            }
        }
        return !vaUnmapBuffer(display, image.buf) &&
               !vaPutImage(display, surfaces[0], image.image_id, 0, 0, width, height, 0, 0, width, height);
    }

    bool bitrate(int value) override {
        s.bitrate = value;
        frame = 0; // Apply the new rate at the next sequence boundary.
        return true;
    }

    bool encode(const uint8_t *pixels, bool force, int &key) override {
        if (!upload(pixels)) return false;
        if (force || frame >= s.gop) frame = 0;
        key = frame == 0;
        if (key) ++idr;

        VAEncSequenceParameterBufferH264 seq{};
        seq.level_idc = 52;
        seq.intra_period = seq.intra_idr_period = s.gop;
        seq.ip_period = 1;
        seq.bits_per_second = s.bitrate;
        seq.max_num_ref_frames = 1;
        seq.picture_width_in_mbs = width / 16;
        seq.picture_height_in_mbs = height / 16;
        seq.seq_fields.bits.chroma_format_idc = 1;
        seq.seq_fields.bits.frame_mbs_only_flag = 1;
        seq.seq_fields.bits.direct_8x8_inference_flag = 1;
        seq.seq_fields.bits.log2_max_frame_num_minus4 = 12;
        seq.seq_fields.bits.log2_max_pic_order_cnt_lsb_minus4 = 12;
        seq.frame_cropping_flag = width != s.width || height != s.height;
        seq.frame_crop_right_offset = (width - s.width) / 2;
        seq.frame_crop_bottom_offset = (height - s.height) / 2;
        seq.vui_parameters_present_flag = 1;
        seq.vui_fields.bits.timing_info_present_flag = 1;
        seq.vui_fields.bits.fixed_frame_rate_flag = 1;
        seq.num_units_in_tick = 1;
        seq.time_scale = 2 * s.fps;

        VAEncPictureParameterBufferH264 pic{};
        pic.CurrPic.picture_id = surfaces[next];
        pic.CurrPic.frame_idx = pic.frame_num = frame;
        pic.CurrPic.TopFieldOrderCnt = pic.CurrPic.BottomFieldOrderCnt = frame * 2;
        pic.coded_buf = coded;
        pic.pic_init_qp = 26;
        pic.pic_fields.bits.idr_pic_flag = key;
        pic.pic_fields.bits.reference_pic_flag = 1;
        pic.pic_fields.bits.entropy_coding_mode_flag = 1;
        pic.pic_fields.bits.deblocking_filter_control_present_flag = 1;

        VAEncSliceParameterBufferH264 slice{};
        slice.macroblock_info = VA_INVALID_ID;
        slice.num_macroblocks = seq.picture_width_in_mbs * seq.picture_height_in_mbs;
        slice.slice_type = key ? 2 : 0;
        slice.idr_pic_id = idr;
        slice.pic_order_cnt_lsb = frame * 2;
        VAPictureH264 invalid{};
        invalid.picture_id = VA_INVALID_SURFACE;
        invalid.flags = VA_PICTURE_H264_INVALID;
        for (auto &ref : pic.ReferenceFrames) ref = invalid;
        for (auto &ref : slice.RefPicList0) ref = invalid;
        for (auto &ref : slice.RefPicList1) ref = invalid;
        if (!key) pic.ReferenceFrames[0] = slice.RefPicList0[0] = previous;

        struct { VAEncMiscParameterType type; VAEncMiscParameterRateControl data; } rate{};
        rate.type = VAEncMiscParameterTypeRateControl;
        rate.data.bits_per_second = s.bitrate;
        rate.data.target_percentage = 100;
        rate.data.window_size = 1000;
        rate.data.initial_qp = 26;
        struct { VAEncMiscParameterType type; VAEncMiscParameterFrameRate data; } fps{};
        fps.type = VAEncMiscParameterTypeFrameRate;
        fps.data.framerate = s.fps;

        VABufferID ids[5];
        int count = 0;
        auto add = [&](VABufferType type, auto &data) {
            if (vaCreateBuffer(display, ctx, type, sizeof(data), 1, &data, &ids[count])) return false;
            ++count;
            return true;
        };
        bool ok = (!key || (add(VAEncSequenceParameterBufferType, seq) &&
                            add(VAEncMiscParameterBufferType, rate) && add(VAEncMiscParameterBufferType, fps))) &&
                  add(VAEncPictureParameterBufferType, pic) && add(VAEncSliceParameterBufferType, slice) &&
                  !vaBeginPicture(display, ctx, surfaces[0]);
        if (ok) {
            ok = !vaRenderPicture(display, ctx, ids, count);
            ok = !vaEndPicture(display, ctx) && ok;
        }
        for (int i = 0; i < count; ++i) vaDestroyBuffer(display, ids[i]);
        if (!ok || vaSyncSurface(display, surfaces[0])) return false;
        void *mapping;
        if (vaMapBuffer(display, coded, &mapping)) return false;
        bytes.clear();
        try {
            for (auto seg = static_cast<VACodedBufferSegment *>(mapping); seg;
                 seg = static_cast<VACodedBufferSegment *>(seg->next)) {
                if (seg->status & (VA_CODED_BUF_STATUS_FRAME_SIZE_OVERFLOW | VA_CODED_BUF_STATUS_SLICE_OVERFLOW_MASK)) {
                    ok = false;
                    break;
                }
                auto data = static_cast<uint8_t *>(seg->buf);
                if (seg->size) bytes.insert(bytes.end(), data, data + seg->size);
            }
        } catch (...) {
            vaUnmapBuffer(display, coded);
            throw;
        }
        if (vaUnmapBuffer(display, coded) || !ok || bytes.empty()) return false;
        previous = pic.CurrPic;
        previous.flags = VA_PICTURE_H264_SHORT_TERM_REFERENCE;
        next = 3 - next;
        ++frame;
        return true;
    }
};
}

Encoder *open_vaapi(Settings settings) {
    auto encoder = std::make_unique<VaEncoder>(settings);
    return encoder->start() ? encoder.release() : nullptr;
}
