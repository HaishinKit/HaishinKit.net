#include "nvidia_loader.h"
#include "encoder.h"
#include <nvEncodeAPI.h>
#include <climits>
#include <cstring>
#include <memory>
#ifdef _WIN32
#include <d3d11.h>
#include <wrl/client.h>
#elif __has_include(<dynlink_cuda.h>) && __has_include(<EGL/egl.h>) && __has_include(<EGL/eglext.h>)
#include <EGL/egl.h>
#include <EGL/eglext.h>
#if defined(EGL_NV_device_cuda) && defined(EGL_EXT_image_dma_buf_import_modifiers)
#define HK_NVENC_DMABUF
#include "nvenc_dmabuf.h"
#endif
#endif

namespace {
struct NvEncoder final : Encoder {
    using Encoder::Encoder;
    hk::NvidiaLibrary cuda = hk::NvidiaLibrary::cuda();
    hk::NvidiaLibrary nv = hk::NvidiaLibrary::nvenc();
    void *context = nullptr, *session = nullptr;
    bool initialized = false;
    int (*destroy)(void *) = nullptr;
    NV_ENCODE_API_FUNCTION_LIST api{};
    NV_ENC_CONFIG config{};
    NV_ENC_INITIALIZE_PARAMS init{};
#ifdef _WIN32
    Microsoft::WRL::ComPtr<ID3D11Device> device;
    Microsoft::WRL::ComPtr<ID3D11DeviceContext> immediate;
#endif
    struct Slot {
#ifdef HK_NVENC_DMABUF
        // A reordered submission can still be reading this copy after the mixer
        // has recycled the original DMA-BUF and prepared the next input.
        std::unique_ptr<hk::DmaBufInput> dma;
#endif
#ifdef _WIN32
        Microsoft::WRL::ComPtr<ID3D11Texture2D> texture;
#endif
        NV_ENC_REGISTERED_PTR registered = nullptr;
        NV_ENC_INPUT_PTR mapped = nullptr;
        NV_ENC_CREATE_INPUT_BUFFER input{};
        NV_ENC_CREATE_BITSTREAM_BUFFER output{};
    };
    std::vector<Slot> slots;
    size_t head = 0, pending = 0;
    bool eosSent = false;

    bool endInput() {
        if (eosSent) return true;
        eosSent = true;
        NV_ENC_PIC_PARAMS eos{};
        eos.version = NV_ENC_PIC_PARAMS_VER;
        eos.encodePicFlags = NV_ENC_PIC_FLAG_EOS;
        return api.nvEncEncodePicture(session, &eos) == NV_ENC_SUCCESS;
    }

    ~NvEncoder() override {
        if (session) {
            if (initialized) endInput();
            for (const auto &slot : slots) {
                if (slot.mapped) api.nvEncUnmapInputResource(session, slot.mapped);
                if (slot.registered) api.nvEncUnregisterResource(session, slot.registered);
                if (slot.output.bitstreamBuffer) api.nvEncDestroyBitstreamBuffer(session, slot.output.bitstreamBuffer);
                if (slot.input.inputBuffer) api.nvEncDestroyInputBuffer(session, slot.input.inputBuffer);
            }
            api.nvEncDestroyEncoder(session);
        }
#ifdef HK_NVENC_DMABUF
        for (auto &slot : slots) slot.dma.reset();
#endif
        if (context) destroy(context);
    }

    bool start(int profile = 0, uint32_t level = 0, int bFrames = 0, bool hlg = false) {
        if (!nv) return false;
        auto load = nv.symbol<decltype(NvEncodeAPICreateInstance)>("NvEncodeAPICreateInstance");
        api.version = NV_ENCODE_API_FUNCTION_LIST_VER;
        if (!load || load(&api)) return false;
        NV_ENC_OPEN_ENCODE_SESSION_EX_PARAMS open{};
        open.version = NV_ENC_OPEN_ENCODE_SESSION_EX_PARAMS_VER;
#ifdef _WIN32
        if (device) {
            open.device = device.Get();
            open.deviceType = NV_ENC_DEVICE_TYPE_DIRECTX;
            device->GetImmediateContext(&immediate);
        } else
#endif
        if (!openCuda(open)) return false;
        open.apiVersion = NVENCAPI_VERSION;
        if (api.nvEncOpenEncodeSessionEx(&open, &session)) return false;
        return configure(profile, level, bFrames, hlg);
    }

    bool openCuda(NV_ENC_OPEN_ENCODE_SESSION_EX_PARAMS &open) {
        if (!cuda) return false;
        auto cuInit = cuda.symbol<int(unsigned)>("cuInit");
        auto create = cuda.symbol<int(void **, unsigned, int)>("cuCtxCreate_v2");
        auto pop = cuda.symbol<int(void **)>("cuCtxPopCurrent_v2");
        destroy = cuda.symbol<int(void *)>("cuCtxDestroy_v2");
        void *popped;
        if (!cuInit || !create || !destroy || !pop || cuInit(0) ||
            create(&context, 0, hk::cudaDevice()) || pop(&popped)) return false;

        open.device = context;
        open.deviceType = NV_ENC_DEVICE_TYPE_CUDA;
        return true;
    }

    bool configure(int profile, uint32_t level, int bFrames, bool hlg) {

        init.version = NV_ENC_INITIALIZE_PARAMS_VER;
        init.encodeGUID = s.codec == 0 ? NV_ENC_CODEC_H264_GUID :
                          s.codec == 1 ? NV_ENC_CODEC_HEVC_GUID : NV_ENC_CODEC_AV1_GUID;
        init.presetGUID = NV_ENC_PRESET_P2_GUID;
        init.tuningInfo = bFrames ? NV_ENC_TUNING_INFO_HIGH_QUALITY : NV_ENC_TUNING_INFO_ULTRA_LOW_LATENCY;
        if (bFrames) {
            NV_ENC_CAPS_PARAM caps{};
            caps.version = NV_ENC_CAPS_PARAM_VER;
            caps.capsToQuery = NV_ENC_CAPS_NUM_MAX_BFRAMES;
            int limit = 0;
            if (api.nvEncGetEncodeCaps(session, init.encodeGUID, &caps, &limit) || bFrames > limit)
                return false;
        }
        if (hlg) {
            NV_ENC_CAPS_PARAM caps{};
            caps.version = NV_ENC_CAPS_PARAM_VER;
            caps.capsToQuery = NV_ENC_CAPS_SUPPORT_10BIT_ENCODE;
            int supported = 0;
            if (api.nvEncGetEncodeCaps(session, init.encodeGUID, &caps, &supported) || !supported)
                return false;
        }
        init.encodeWidth = init.darWidth = s.width;
        init.encodeHeight = init.darHeight = s.height;
        init.frameRateNum = s.fps;
        init.frameRateDen = 1;
        init.enablePTD = 1;
        NV_ENC_PRESET_CONFIG preset{};
        preset.version = NV_ENC_PRESET_CONFIG_VER;
        preset.presetCfg.version = NV_ENC_CONFIG_VER;
        if (api.nvEncGetEncodePresetConfigEx(session, init.encodeGUID, init.presetGUID,
                                             init.tuningInfo, &preset)) return false;
        init.encodeConfig = &config;
        config = preset.presetCfg;
        config.version = NV_ENC_CONFIG_VER;
        config.gopLength = s.gop;
        config.frameIntervalP = 1 + bFrames;
        config.rcParams.enableLookahead = 0;
        config.rcParams.zeroReorderDelay = bFrames == 0;
        config.rcParams.rateControlMode = NV_ENC_PARAMS_RC_CBR;
        config.rcParams.averageBitRate = s.bitrate;
        auto &format = config.encodeCodecConfig;
        if (s.codec == 0) {
            if (profile == 66) {
                config.profileGUID = NV_ENC_H264_PROFILE_BASELINE_GUID;
                format.h264Config.entropyCodingMode = NV_ENC_H264_ENTROPY_CODING_MODE_CAVLC;
            } else if (profile == 77 || (!profile && bFrames)) config.profileGUID = NV_ENC_H264_PROFILE_MAIN_GUID;
            else if (profile == 100) config.profileGUID = NV_ENC_H264_PROFILE_HIGH_GUID;
            if (level) format.h264Config.level = level;
            if (bFrames) format.h264Config.useBFramesAsRef = NV_ENC_BFRAME_REF_MODE_DISABLED;
            format.h264Config.repeatSPSPPS = 1;
            format.h264Config.idrPeriod = s.gop;
        } else if (s.codec == 1) {
            format.hevcConfig.repeatSPSPPS = 1;
            format.hevcConfig.idrPeriod = s.gop;
            if (bFrames) {
                config.profileGUID = NV_ENC_HEVC_PROFILE_MAIN_GUID;
                format.hevcConfig.useBFramesAsRef = NV_ENC_BFRAME_REF_MODE_DISABLED;
            }
            if (hlg) {
                config.profileGUID = NV_ENC_HEVC_PROFILE_MAIN10_GUID;
                auto &hevc = format.hevcConfig;
                hevc.chromaFormatIDC = 1;
                hevc.disableSPSPPS = 0;
#if NVENCAPI_MAJOR_VERSION > 12 || (NVENCAPI_MAJOR_VERSION == 12 && NVENCAPI_MINOR_VERSION >= 2)
                hevc.inputBitDepth = hevc.outputBitDepth = NV_ENC_BIT_DEPTH_10;
#else
                hevc.pixelBitDepthMinus8 = 2;
#endif
                auto &vui = hevc.hevcVUIParameters;
                vui.videoSignalTypePresentFlag = 1;
                vui.videoFormat = NV_ENC_VUI_VIDEO_FORMAT_UNSPECIFIED;
                vui.videoFullRangeFlag = 0;
                vui.colourDescriptionPresentFlag = 1;
                vui.colourPrimaries = NV_ENC_VUI_COLOR_PRIMARIES_BT2020;
                vui.transferCharacteristics = NV_ENC_VUI_TRANSFER_CHARACTERISTIC_ARIB_STD_B67;
                vui.colourMatrix = NV_ENC_VUI_MATRIX_COEFFS_BT2020_NCL;
            }
        } else {
            // Enhanced RTMP expects a Main-profile low-overhead sequence
            // header without decoder model or timing fields on each keyframe.
            config.profileGUID = NV_ENC_AV1_PROFILE_MAIN_GUID;
            format.av1Config.chromaFormatIDC = 1;
            format.av1Config.enableTimingInfo = 0;
            format.av1Config.enableDecoderModelInfo = 0;
            format.av1Config.disableSeqHdr = 0;
            format.av1Config.repeatSeqHdr = 1;
            format.av1Config.outputAnnexBFormat = 0;
            format.av1Config.idrPeriod = s.gop;
            if (hlg) {
                auto &av1 = format.av1Config;
#if NVENCAPI_MAJOR_VERSION > 12 || (NVENCAPI_MAJOR_VERSION == 12 && NVENCAPI_MINOR_VERSION >= 2)
                av1.inputBitDepth = av1.outputBitDepth = NV_ENC_BIT_DEPTH_10;
#else
                av1.inputPixelBitDepthMinus8 = av1.pixelBitDepthMinus8 = 2;
#endif
                av1.colorPrimaries = NV_ENC_VUI_COLOR_PRIMARIES_BT2020;
                av1.transferCharacteristics = NV_ENC_VUI_TRANSFER_CHARACTERISTIC_ARIB_STD_B67;
                av1.matrixCoefficients = NV_ENC_VUI_MATRIX_COEFFS_BT2020_NCL;
                av1.colorRange = 0;
                av1.chromaSamplePosition = 0;
            }
        }
        initialized = !api.nvEncInitializeEncoder(session, &init);
        if (!initialized) return false;
        // NVENC needs at least four extra input/output pairs when reordering.
        // Keep the existing one-in/one-out path for low-latency sessions.
        slots.resize(bFrames ? 2 * bFrames + 4 : 1);
        for (auto &slot : slots) {
            auto &input = slot.input;
            input.version = NV_ENC_CREATE_INPUT_BUFFER_VER;
            input.width = s.width;
            input.height = s.height;
            input.bufferFmt = hlg ? NV_ENC_BUFFER_FORMAT_YUV420_10BIT : NV_ENC_BUFFER_FORMAT_NV12;
            slot.output.version = NV_ENC_CREATE_BITSTREAM_BUFFER_VER;
            if (api.nvEncCreateBitstreamBuffer(session, &slot.output)) return false;
#ifdef _WIN32
            if (device) {
                // The mixer can recycle its borrowed frame immediately. Hold one
                // registered GPU copy per slot until its output has been locked.
                D3D11_TEXTURE2D_DESC desc{};
                desc.Width = s.width;
                desc.Height = s.height;
                desc.ArraySize = desc.MipLevels = desc.SampleDesc.Count = 1;
                desc.Format = hlg ? DXGI_FORMAT_P010 : DXGI_FORMAT_NV12;
                if (FAILED(device->CreateTexture2D(&desc, nullptr, &slot.texture))) return false;
                NV_ENC_REGISTER_RESOURCE reg{};
                reg.version = NV_ENC_REGISTER_RESOURCE_VER;
                reg.resourceType = NV_ENC_INPUT_RESOURCE_TYPE_DIRECTX;
                reg.resourceToRegister = slot.texture.Get();
                reg.width = s.width;
                reg.height = s.height;
                reg.bufferFormat = input.bufferFmt;
                if (api.nvEncRegisterResource(session, &reg)) return false;
                slot.registered = reg.registeredResource;
                continue;
            }
#endif
            if (api.nvEncCreateInputBuffer(session, &input)) return false;
        }
        return true;
    }

    bool bitrate(int value) override {
        auto next = config;
        next.rcParams.averageBitRate = value;
        NV_ENC_RECONFIGURE_PARAMS change{};
        change.version = NV_ENC_RECONFIGURE_PARAMS_VER;
        change.reInitEncodeParams = init;
        change.reInitEncodeParams.encodeConfig = &next;
        if (api.nvEncReconfigureEncoder(session, &change)) return false;
        config = next;
        return true;
    }

    bool encode(const uint8_t *pixels, bool force, int &key) override {
        int64_t unused;
        return step(pixels, force, 0, key, unused) > 0;
    }

    // A successful submission can release a whole group after NEED_MORE_INPUT.
    // Lock in submission order. With lookahead disabled, leave at most the
    // configured B-frame delay queued between groups. EOS releases the tail.
    int step(const uint8_t *pixels, bool force, int64_t pts, int &key, int64_t &outputPts,
             bool finish = false, void *texture = nullptr) {
        if (pixels || texture) {
            if (eosSent || pending == slots.size()) return -1;
            auto &slot = slots[(head + pending) % slots.size()];
            const auto status = submit(slot, pixels, texture, force, pts);
            if (status != NV_ENC_SUCCESS && status != NV_ENC_ERR_NEED_MORE_INPUT) return -1;
            ++pending;
            if (status == NV_ENC_ERR_NEED_MORE_INPUT) return 0;
        } else if (finish) {
            if (!endInput()) return -1;
            if (!pending) return 0;
        } else if (pending < static_cast<size_t>(config.frameIntervalP)) {
            return 0;
        }
        if (!read(slots[head].output, key, outputPts) || bytes.empty() || bytes.size() > INT_MAX) return -1;
        if (slots[head].mapped) {
            if (api.nvEncUnmapInputResource(session, slots[head].mapped)) return -1;
            slots[head].mapped = nullptr;
        }
        head = (head + 1) % slots.size();
        --pending;
        return static_cast<int>(bytes.size());
    }

    NVENCSTATUS submit(Slot &slot, const uint8_t *pixels, [[maybe_unused]] void *texture, bool force, int64_t pts) {
        auto &input = slot.input;
#ifdef _WIN32
        if (device) {
            if (!texture) return NV_ENC_ERR_INVALID_PARAM;
            immediate->CopyResource(slot.texture.Get(), static_cast<ID3D11Texture2D *>(texture));
            NV_ENC_MAP_INPUT_RESOURCE map{};
            map.version = NV_ENC_MAP_INPUT_RESOURCE_VER;
            map.registeredResource = slot.registered;
            if (auto status = api.nvEncMapInputResource(session, &map)) return status;
            slot.mapped = map.mappedResource;
            return encodeSlot(slot, slot.mapped, 0, force, pts);
        }
#endif
#ifdef HK_NVENC_DMABUF
        if (texture && slot.dma && slot.mapped)
            return encodeSlot(slot, slot.mapped, static_cast<uint32_t>(slot.dma->pitch), force, pts);
        if (slot.mapped) {
            if (auto status = api.nvEncUnmapInputResource(session, slot.mapped)) return status;
            slot.mapped = nullptr;
        }
#endif
        if (!pixels) return NV_ENC_ERR_INVALID_PARAM;
        NV_ENC_LOCK_INPUT_BUFFER lock{};
        lock.version = NV_ENC_LOCK_INPUT_BUFFER_VER;
        lock.inputBuffer = input.inputBuffer;
        if (auto status = api.nvEncLockInputBuffer(session, &lock)) return status;
        const size_t rowBytes = input.bufferFmt == NV_ENC_BUFFER_FORMAT_YUV420_10BIT ? 2 * s.width : s.width;
        if (!lock.bufferDataPtr || lock.pitch < rowBytes) {
            api.nvEncUnlockInputBuffer(session, input.inputBuffer);
            return NV_ENC_ERR_INVALID_PARAM;
        }
        for (int y = 0; y < s.height * 3 / 2; ++y)
            std::memcpy(static_cast<uint8_t *>(lock.bufferDataPtr) + y * lock.pitch, pixels + y * rowBytes, rowBytes);
        if (auto status = api.nvEncUnlockInputBuffer(session, input.inputBuffer)) return status;

        return encodeSlot(slot, input.inputBuffer, lock.pitch, force, pts);
    }

    NVENCSTATUS encodeSlot(Slot &slot, NV_ENC_INPUT_PTR buffer, uint32_t pitch, bool force, int64_t pts) {
        NV_ENC_PIC_PARAMS frame{};
        frame.version = NV_ENC_PIC_PARAMS_VER;
        frame.inputWidth = s.width;
        frame.inputHeight = s.height;
        frame.inputPitch = pitch;
        frame.inputBuffer = buffer;
        frame.bufferFmt = slot.input.bufferFmt;
        frame.outputBitstream = slot.output.bitstreamBuffer;
        frame.inputTimeStamp = static_cast<uint64_t>(pts);
        frame.pictureStruct = NV_ENC_PIC_STRUCT_FRAME;
        if (force) frame.encodePicFlags = NV_ENC_PIC_FLAG_FORCEIDR;
        return api.nvEncEncodePicture(session, &frame);
    }

    bool read(const NV_ENC_CREATE_BITSTREAM_BUFFER &output, int &key, int64_t &outputPts) {
        NV_ENC_LOCK_BITSTREAM result{};
        result.version = NV_ENC_LOCK_BITSTREAM_VER;
        result.outputBitstream = output.bitstreamBuffer;
        if (api.nvEncLockBitstream(session, &result)) return false;
        outputPts = static_cast<int64_t>(result.outputTimeStamp);
        key = result.pictureType == NV_ENC_PIC_TYPE_IDR;
        auto data = static_cast<uint8_t *>(result.bitstreamBufferPtr);
        try {
            bytes.assign(data, data + result.bitstreamSizeInBytes);
        } catch (...) {
            api.nvEncUnlockBitstream(session, output.bitstreamBuffer);
            throw;
        }
        return !api.nvEncUnlockBitstream(session, output.bitstreamBuffer);
    }
};
}

Encoder *open_nvenc(Settings settings) {
    auto encoder = std::make_unique<NvEncoder>(settings);
    return encoder->start() ? encoder.release() : nullptr;
}

// Keep hk_hw_create and its by-value Settings ABI unchanged for older callers.
static Encoder *openMain10(Settings s, int codec) noexcept {
    if (s.codec != codec || s.width < 16 || s.height < 16 || s.width > 8192 || s.height > 8192 ||
        ((s.width | s.height) & 1) || s.fps < 1 || s.fps > 240 || s.bitrate <= 0 || s.gop <= 0) return nullptr;
    try {
        auto encoder = std::make_unique<NvEncoder>(s);
        return encoder->start(0, 0, 0, true) ? encoder.release() : nullptr;
    } catch (...) { return nullptr; }
}

extern "C" Encoder *hk_nvenc_create_hevc_hlg(Settings settings) noexcept {
    return openMain10(settings, 1);
}

extern "C" Encoder *hk_nvenc_create_av1_hlg(Settings settings) noexcept {
    return openMain10(settings, 2);
}

extern "C" Encoder *hk_nvenc_create_hevc(Settings s, int bFrames) noexcept {
    if (s.codec != 1 || bFrames < 1 || bFrames > 4 || s.gop < 3 ||
        s.width < 16 || s.height < 16 || s.width > 16384 || s.height > 16384 ||
        ((s.width | s.height) & 1) || s.fps < 1 || s.fps > 1000 || s.bitrate <= 0) return nullptr;
    try {
        auto encoder = std::make_unique<NvEncoder>(s);
        return encoder->start(0, 0, bFrames) ? encoder.release() : nullptr;
    } catch (...) { return nullptr; }
}

extern "C" Encoder *hk_nvenc_create_avc(Settings settings, int profile, uint32_t level, int bFrames) noexcept {
    if (settings.codec != 0 || (profile && profile != 66 && profile != 77 && profile != 100) ||
        bFrames < 0 || bFrames > 4 || (profile == 66 && bFrames)) return nullptr;
    try {
        auto encoder = std::make_unique<NvEncoder>(settings);
        return encoder->start(profile, level, bFrames) ? encoder.release() : nullptr;
    } catch (...) { return nullptr; }
}

#ifdef _WIN32
extern "C" Encoder *hk_nvenc_create_dxgi(ID3D11Device *device, Settings s, int profile, uint32_t level,
                                          int bFrames, int hlg) noexcept {
    if (!device || s.width < 16 || s.height < 16 || s.width > 8192 || s.height > 8192 ||
        ((s.width | s.height) & 1) || s.fps < 1 || s.fps > 240 || s.bitrate <= 0 || s.gop <= 0 ||
        s.codec < 0 || s.codec > 2 || bFrames < 0 || bFrames > 4 ||
        (s.codec != 0 && (profile || level)) || (hlg && s.codec == 0) ||
        (profile && profile != 66 && profile != 77 && profile != 100) ||
        (bFrames && (hlg || s.codec == 2 || profile == 66)))
        return nullptr;
    try {
        auto encoder = std::make_unique<NvEncoder>(s);
        encoder->device = device;
        return encoder->start(profile, level, bFrames, hlg != 0) ? encoder.release() : nullptr;
    } catch (...) { return nullptr; }
}

extern "C" int hk_nvenc_encode_dxgi(Encoder *encoder, ID3D11Texture2D *texture, int force, int64_t pts,
                                    const uint8_t **out, int *key, int64_t *outputPts) noexcept {
    try {
        if (!texture) return -1;
        auto &nv = *static_cast<NvEncoder *>(encoder);
        int size = nv.step(nullptr, force != 0, pts, *key, *outputPts, false, texture);
        *out = size > 0 ? nv.bytes.data() : nullptr;
        return size;
    } catch (...) { return -1; }
}
#endif

#ifdef HK_NVENC_DMABUF
// Before submission, copy to a private pitched allocation. On any unsupported
// modifier, EGL/CUDA or NVENC mapping failure the caller can still submit bytes.
extern "C" int hk_nvenc_prepare_dmabuf(Encoder *encoder, int width, int height, int p010,
    int surfaceWidth, int surfaceHeight, int fd, int uvFd, int yOffset, int yPitch,
    int uvOffset, int uvPitch, uint64_t modifier, uint64_t uvModifier) noexcept {
    try {
        auto nv = dynamic_cast<NvEncoder *>(encoder);
        if (!nv || nv->s.width != width || nv->s.height != height ||
            nv->eosSent || nv->pending >= nv->slots.size()) return 0;
        auto &slot = nv->slots[(nv->head + nv->pending) % nv->slots.size()];
        if ((slot.input.bufferFmt == NV_ENC_BUFFER_FORMAT_YUV420_10BIT) != (p010 != 0)) return 0;
        if (slot.mapped) {
            if (nv->api.nvEncUnmapInputResource(nv->session, slot.mapped)) return 0;
            slot.mapped = nullptr;
        }
        if (!slot.dma) slot.dma = std::make_unique<hk::DmaBufInput>(nv->cuda, nv->context);
        if (!slot.dma->prepare(width, height, p010 != 0, surfaceWidth, surfaceHeight, fd, uvFd,
                              yOffset, yPitch, uvOffset, uvPitch, modifier, uvModifier)) return 0;
        if (!slot.registered) {
            NV_ENC_REGISTER_RESOURCE reg{};
            reg.version = NV_ENC_REGISTER_RESOURCE_VER;
            reg.resourceType = NV_ENC_INPUT_RESOURCE_TYPE_CUDADEVICEPTR;
            reg.resourceToRegister = reinterpret_cast<void *>(slot.dma->buffer);
            reg.width = width;
            reg.height = height;
            reg.pitch = static_cast<uint32_t>(slot.dma->pitch);
            reg.bufferFormat = slot.input.bufferFmt;
            if (nv->api.nvEncRegisterResource(nv->session, &reg)) return 0;
            slot.registered = reg.registeredResource;
        }
        NV_ENC_MAP_INPUT_RESOURCE map{};
        map.version = NV_ENC_MAP_INPUT_RESOURCE_VER;
        map.registeredResource = slot.registered;
        if (nv->api.nvEncMapInputResource(nv->session, &map)) return 0;
        slot.mapped = map.mappedResource;
        return 1;
    } catch (...) { return 0; }
}

extern "C" int hk_nvenc_encode_dmabuf_pts(Encoder *encoder, int force, int64_t pts,
                                          const uint8_t **out, int *key, int64_t *outputPts) noexcept {
    try {
        auto nv = dynamic_cast<NvEncoder *>(encoder);
        if (!nv || nv->pending >= nv->slots.size()) return -1;
        auto &slot = nv->slots[(nv->head + nv->pending) % nv->slots.size()];
        if (!slot.dma || !slot.mapped) return -1;
        int size = nv->step(nullptr, force != 0, pts, *key, *outputPts, false, slot.dma.get());
        *out = size > 0 ? nv->bytes.data() : nullptr;
        return size;
    } catch (...) { return -1; }
}

// Retain the synchronous AV1 ABI for existing clients.
extern "C" int hk_nvenc_encode_dmabuf(Encoder *encoder, int force, int64_t pts, const uint8_t **out, int *key) noexcept {
    int64_t outputPts;
    return hk_nvenc_encode_dmabuf_pts(encoder, force, pts, out, key, &outputPts);
}
#endif

// Existing entry point for reordered AVC and HEVC output. The codec is fixed at creation.
extern "C" int hk_nvenc_encode_avc(Encoder *encoder, const uint8_t *pixels, int force, int64_t pts,
                                    const uint8_t **out, int *key, int64_t *outputPts, int finish) noexcept {
    try {
        auto &nv = *static_cast<NvEncoder *>(encoder);
        int size = nv.step(pixels, force != 0, pts, *key, *outputPts, finish != 0);
        *out = size > 0 ? nv.bytes.data() : nullptr;
        return size;
    } catch (...) { return -1; }
}
