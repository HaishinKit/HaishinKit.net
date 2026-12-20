#include <cstdint>
#include "nvidia_loader.h"
#include <memory>
#include <vector>
#include <dynlink_cuda.h>
#include <dynlink_nvcuvid.h>
#include "nvdec_output.h"

namespace {
struct Frame {
    int width, height, full, matrix;
    int64_t pts;
    const uint8_t* data;
};

struct Decoder {
    hk::NvidiaLibrary cuda = hk::NvidiaLibrary::cuda();
    hk::NvidiaLibrary nv = hk::NvidiaLibrary::nvdec();
    tcuCtxPushCurrent_v2* push = cuda.symbol<tcuCtxPushCurrent_v2>("cuCtxPushCurrent_v2");
    tcuCtxPopCurrent_v2* pop = cuda.symbol<tcuCtxPopCurrent_v2>("cuCtxPopCurrent_v2");
    tcuCtxDestroy_v2* destroy = cuda.symbol<tcuCtxDestroy_v2>("cuCtxDestroy_v2");
    tcuMemcpy2D_v2* copy = cuda.symbol<tcuMemcpy2D_v2>("cuMemcpy2D_v2");
    tcuvidDestroyVideoParser* closeParser = nv.symbol<tcuvidDestroyVideoParser>("cuvidDestroyVideoParser");
    tcuvidParseVideoData* parse = nv.symbol<tcuvidParseVideoData>("cuvidParseVideoData");
    tcuvidCreateDecoder* create = nv.symbol<tcuvidCreateDecoder>("cuvidCreateDecoder");
    tcuvidDestroyDecoder* close = nv.symbol<tcuvidDestroyDecoder>("cuvidDestroyDecoder");
    tcuvidDecodePicture* decode = nv.symbol<tcuvidDecodePicture>("cuvidDecodePicture");
    tcuvidMapVideoFrame64* map = nv.symbol<tcuvidMapVideoFrame64>("cuvidMapVideoFrame64");
    tcuvidUnmapVideoFrame64* unmap = nv.symbol<tcuvidUnmapVideoFrame64>("cuvidUnmapVideoFrame64");

    CUcontext context{};
    CUvideoparser parser{};
    CUvideodecoder decoder{};
    CUVIDDECODECAPS caps{};
    Frame format{};
    struct Output { Frame frame; std::vector<uint8_t> pixels; };
    std::vector<Output> outputs;
    using Transfer = int (*)(void *, const Frame *, hk::NvdecTransfer *, int);
    Transfer transfer = nullptr;
    void *user = nullptr;
    size_t next = 0;
    bool failed = false;

    ~Decoder() {
        if (context) {
            CUcontext previous;
            bool current = !push(context);
            if (parser) closeParser(parser);
            if (decoder) close(decoder);
            if (current) pop(&previous);
            destroy(context);
        }
    }

    bool hlg = false;

    bool start(int codec, bool requestHlg) {
        if (codec < 0 || codec > 2 || (requestHlg && codec == 0)) return false;
        hlg = requestHlg;
        auto init = cuda.symbol<tcuInit>("cuInit");
        auto open = cuda.symbol<tcuCtxCreate_v2>("cuCtxCreate_v2");
        auto query = nv.symbol<tcuvidGetDecoderCaps>("cuvidGetDecoderCaps");
        auto openParser = nv.symbol<tcuvidCreateVideoParser>("cuvidCreateVideoParser");
        if (!init || !open || !query || !openParser || !push || !pop || !destroy || !copy ||
            !closeParser || !parse || !create || !close || !decode || !map || !unmap ||
            init(0) || open(&context, 0, hk::cudaDevice())) return false;

        caps.eCodecType = codec == 0 ? cudaVideoCodec_H264 : codec == 1 ? cudaVideoCodec_HEVC : cudaVideoCodec_AV1;
        caps.eChromaFormat = cudaVideoChromaFormat_420;
        caps.nBitDepthMinus8 = hlg ? 2 : 0;
        CUVIDPARSERPARAMS p{};
        p.CodecType = caps.eCodecType;
        p.ulMaxNumDecodeSurfaces = 1; // Sequence callback returns the actual DPB size.
        p.ulClockRate = 10000000;
        p.pUserData = this;
        p.pfnSequenceCallback = [](void* user, CUVIDEOFORMAT* f) {
            auto& d = *static_cast<Decoder*>(user);
            int count = d.sequence(*f);
            if (!count) d.failed = true;
            return count;
        };
        p.pfnDecodePicture = [](void* user, CUVIDPICPARAMS* pic) -> int {
            auto& d = *static_cast<Decoder*>(user);
            if (!d.decoder || d.decode(d.decoder, pic)) d.failed = true;
            return !d.failed;
        };
        p.pfnDisplayPicture = [](void* user, CUVIDPARSERDISPINFO* pic) -> int {
            auto& d = *static_cast<Decoder*>(user);
            try {
                if (!d.display(*pic)) d.failed = true;
            } catch (...) { d.failed = true; }
            return !d.failed;
        };
        bool supported = !query(&caps) && caps.bIsSupported &&
                         (caps.nOutputFormatMask & (1u << surfaceFormat())) &&
                         !openParser(&parser, &p);
        CUcontext current;
        return !pop(&current) && supported;
    }

    // NVDEC exposes 10-bit 4:2:0 in the high bits of a 16-bit P016 surface (P010 layout).
    cudaVideoSurfaceFormat surfaceFormat() const {
        return hlg ? cudaVideoSurfaceFormat_P016 : cudaVideoSurfaceFormat_NV12;
    }

    int sequence(const CUVIDEOFORMAT& f) {
        const auto& area = f.display_area;
        const auto& signal = f.video_signal_description;
        int matrix = signal.matrix_coefficients;
        if (hlg) {
            // BT.2020 primaries, ARIB STD-B67, BT.2020 non-constant luminance.
            if (signal.video_full_range_flag || signal.color_primaries != 9 ||
                signal.transfer_characteristics != 18 || matrix != 9) return 0;
        } else if ((matrix != 1 && matrix != 2 && matrix != 5 && matrix != 6) ||
                   signal.transfer_characteristics == 16 || signal.transfer_characteristics == 18)
            return 0;
        if (f.codec != caps.eCodecType || f.chroma_format != caps.eChromaFormat ||
            f.bit_depth_luma_minus8 != caps.nBitDepthMinus8 ||
            f.bit_depth_chroma_minus8 != caps.nBitDepthMinus8 || !f.progressive_sequence ||
            f.coded_width < caps.nMinWidth || f.coded_width > caps.nMaxWidth ||
            f.coded_height < caps.nMinHeight || f.coded_height > caps.nMaxHeight ||
            f.coded_width > 8192 || f.coded_height > 8192 ||
            f.coded_width * f.coded_height > caps.nMaxMBCount * 256u ||
            area.left < 0 || area.top < 0 || area.right <= area.left || area.bottom <= area.top ||
            unsigned(area.right) > f.coded_width || unsigned(area.bottom) > f.coded_height ||
            ((area.left | area.top | area.right | area.bottom) & 1) || !f.min_num_decode_surfaces)
            return 0;

        CUVIDDECODECREATEINFO c{};
        c.CodecType = f.codec;
        c.ChromaFormat = f.chroma_format;
        c.ulWidth = f.coded_width;
        c.ulHeight = f.coded_height;
        c.ulTargetWidth = area.right - area.left;
        c.ulTargetHeight = area.bottom - area.top;
        c.display_area = {short(area.left), short(area.top), short(area.right), short(area.bottom)};
        c.bitDepthMinus8 = caps.nBitDepthMinus8;
        c.OutputFormat = surfaceFormat();
        c.DeinterlaceMode = cudaVideoDeinterlaceMode_Weave;
        c.ulNumDecodeSurfaces = f.min_num_decode_surfaces;
        c.ulNumOutputSurfaces = 1;
        if (decoder && close(decoder)) return 0;
        decoder = nullptr;
        if (create(&decoder, &c)) return 0;
        format = {int(c.ulTargetWidth), int(c.ulTargetHeight), signal.video_full_range_flag, matrix, 0, nullptr};
        return f.min_num_decode_surfaces;
    }

    bool display(const CUVIDPARSERDISPINFO& pic) {
        if (!decoder || failed || outputs.size() >= 32) return false;
        outputs.push_back({format, {}});
        auto& out = outputs.back();
        out.frame.pts = pic.timestamp;
        const size_t rowBytes = size_t(format.width) * (hlg ? 2 : 1);
        CUVIDPROCPARAMS params{};
        params.progressive_frame = 1;
        unsigned long long address;
        unsigned pitch;
        if (map(decoder, pic.picture_index, &address, &pitch, &params)) return false;
        CUDA_MEMCPY2D m{};
        m.srcMemoryType = CU_MEMORYTYPE_DEVICE;
        m.srcDevice = address;
        m.srcPitch = pitch;
        m.WidthInBytes = rowBytes;
        m.Height = format.height * 3 / 2;
        hk::NvdecTransfer source{cuda, copy, m, unsigned(format.width), unsigned(format.height), hlg};
        bool ok = address && pitch >= rowBytes;
        if (ok && !(transfer && transfer(user, &out.frame, &source, int(outputs.size() - 1)))) {
            // A failed interop attempt falls back to this same mapped picture.
            try {
                out.pixels.resize(rowBytes * m.Height);
                m.dstMemoryType = CU_MEMORYTYPE_HOST;
                m.dstHost = out.pixels.data();
                m.dstPitch = rowBytes;
                ok = !copy(&m);
            } catch (...) { ok = false; }
        }
        return !unmap(decoder, address) && ok;
    }
};
}

static Decoder* openDecoder(int codec, bool hlg) noexcept
try {
    auto d = std::make_unique<Decoder>();
    return d->start(codec, hlg) ? d.release() : nullptr;
} catch (...) { return nullptr; }

extern "C" Decoder* hk_nvdec_create(int codec) { return openDecoder(codec, false); }
extern "C" Decoder* hk_nvdec_create_hlg(int codec) { return openDecoder(codec, true); }

extern "C" void hk_nvdec_destroy(Decoder* d) { delete d; }

extern "C" int hk_nvdec_push(Decoder* d, const uint8_t* data, int length, int64_t pts) {
    if (d->failed || d->push(d->context)) return -1;
    d->outputs.clear();
    d->next = 0;
    CUVIDSOURCEDATAPACKET packet{};
    packet.payload = data;
    packet.payload_size = length;
    packet.timestamp = pts;
    packet.flags = length ? CUVID_PKT_TIMESTAMP | CUVID_PKT_ENDOFPICTURE : CUVID_PKT_ENDOFSTREAM;
    if (d->parse(d->parser, &packet)) d->failed = true;
    CUcontext current;
    return d->pop(&current) || d->failed ? -1 : 0;
}

extern "C" int hk_nvdec_push_gpu(Decoder* d, const uint8_t* data, int length, int64_t pts,
                                  Decoder::Transfer transfer, void *user) {
    d->transfer = transfer;
    d->user = user;
    int result = hk_nvdec_push(d, data, length, pts);
    d->transfer = nullptr;
    d->user = nullptr;
    return result;
}

// Borrowed until the next push. Callers copy each frame before invoking user code.
extern "C" int hk_nvdec_next(Decoder* d, Frame* frame) {
    if (d->next == d->outputs.size()) return 0;
    auto& out = d->outputs[d->next++];
    *frame = out.frame;
    frame->data = out.pixels.empty() ? nullptr : out.pixels.data();
    return 1;
}
