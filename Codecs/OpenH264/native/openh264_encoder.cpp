#include <cstdint>
#include <cstring>
#include <limits>
#include <memory>
#include <vector>
#include <wels/codec_api.h>

struct Encoder {
    ISVCEncoder* codec = nullptr;
    SSourcePicture input{};
    std::vector<uint8_t> i420;
    std::vector<uint8_t> output;

    ~Encoder() {
        if (codec) {
            codec->Uninitialize();
            WelsDestroySVCEncoder(codec);
        }
    }
};

extern "C" Encoder* hk_openh264_encoder_create_v3(int width, int height, int fps, int bitrate, unsigned gop, int profile, int level)
try {
    if (width < 16 || height < 16 || width > 4096 || height > 4096 ||
        (width | height) & 1 || fps < 1 || fps > 60 || bitrate <= 0 || !gop ||
        (profile != PRO_BASELINE && profile != PRO_MAIN && profile != PRO_HIGH))
        return nullptr;

    std::unique_ptr<Encoder> state(new Encoder);
    if (WelsCreateSVCEncoder(&state->codec) != 0 || !state->codec)
        return nullptr;

    SEncParamExt options{};
    if (state->codec->GetDefaultParams(&options) != 0)
        return nullptr;
    options.iUsageType = CAMERA_VIDEO_REAL_TIME;
    options.iPicWidth = width;
    options.iPicHeight = height;
    options.fMaxFrameRate = static_cast<float>(fps);
    options.iTargetBitrate = bitrate;
    options.iRCMode = RC_BITRATE_MODE;
    options.bEnableFrameSkip = true;
    options.iTemporalLayerNum = options.iSpatialLayerNum = 1;
    options.iMultipleThreadIdc = 1;
    options.uiIntraPeriod = gop;
    options.eSpsPpsIdStrategy = CONSTANT_ID;
    auto& layer = options.sSpatialLayers[0];
    layer.iVideoWidth = width;
    layer.iVideoHeight = height;
    layer.fFrameRate = options.fMaxFrameRate;
    layer.iSpatialBitrate = bitrate;
    layer.uiProfileIdc = static_cast<EProfileIdc>(profile);
    if (level) layer.uiLevelIdc = static_cast<ELevelIdc>(level);
    options.iEntropyCodingModeFlag = profile == PRO_BASELINE ? 0 : 1; // CABAC for Main and High.
    if (state->codec->InitializeExt(&options) != 0)
        return nullptr;
    // Check the negotiated configuration. Some libraries clamp unsupported frame rates.
    if (state->codec->GetOption(ENCODER_OPTION_SVC_ENCODE_PARAM_EXT, &options) != 0 ||
        options.fMaxFrameRate != fps || layer.fFrameRate != fps || layer.uiProfileIdc != profile ||
        (level && layer.uiLevelIdc != level))
        return nullptr;

    const int size = width * height;
    state->i420.resize(size * 3 / 2);
    auto& input = state->input;
    input.iColorFormat = videoFormatI420;
    input.iPicWidth = input.iStride[0] = width;
    input.iPicHeight = height;
    input.iStride[1] = input.iStride[2] = width / 2;
    input.pData[0] = state->i420.data();
    input.pData[1] = input.pData[0] + size;
    input.pData[2] = input.pData[1] + size / 4;
    return state.release();
} catch (...) { return nullptr; }

extern "C" Encoder* hk_openh264_encoder_create_v2(int width, int height, int fps, int bitrate, unsigned gop, int profile)
{
    return hk_openh264_encoder_create_v3(width, height, fps, bitrate, gop, profile, 0);
}

// Preserve the original ABI for applications using the Baseline-only binding.
extern "C" Encoder* hk_openh264_encoder_create(int width, int height, int fps, int bitrate, unsigned gop)
{
    return fps <= 30 ? hk_openh264_encoder_create_v2(width, height, fps, bitrate, gop, PRO_BASELINE) : nullptr;
}

extern "C" void hk_openh264_encoder_destroy(Encoder* state) { delete state; }

extern "C" int hk_openh264_encoder_bitrate(Encoder* state, int bitrate)
{
    SBitrateInfo info{SPATIAL_LAYER_ALL, bitrate};
    if (state->codec->SetOption(ENCODER_OPTION_BITRATE, &info) != 0 ||
        state->codec->GetOption(ENCODER_OPTION_BITRATE, &info) != 0)
        return -1;
    return info.iBitrate;
}

// A null input requests SPS/PPS only. Output remains valid until the next call.
extern "C" int hk_openh264_encode(Encoder* state, const uint8_t* nv12, int length,
                                int64_t millis, int force_idr, const uint8_t** data, int* key)
try {
    SFrameBSInfo frame{};
    *data = nullptr;
    *key = 0;
    if (!nv12) {
        if (state->codec->EncodeParameterSets(&frame) != 0)
            return -1;
    } else {
        auto& input = state->input;
        const int size = input.iPicWidth * input.iPicHeight;
        if (length != size * 3 / 2)
            return -1;
        std::memcpy(input.pData[0], nv12, size);
        for (int i = 0; i < size / 4; ++i) {
            input.pData[1][i] = nv12[size + 2*i];
            input.pData[2][i] = nv12[size + 2*i + 1];
        }
        input.uiTimeStamp = millis;
        if (force_idr && state->codec->ForceIntraFrame(true) != 0)
            return -1;
        if (state->codec->EncodeFrame(&input, &frame) != 0)
            return -1;
        if (frame.eFrameType == videoFrameTypeSkip)
            return 0;
        *key = frame.eFrameType == videoFrameTypeIDR;
    }

    auto& output = state->output;
    output.clear();
    if (frame.iLayerNum <= 0 || frame.iLayerNum > MAX_LAYER_NUM_OF_FRAME)
        return -1;
    for (int i = 0; i < frame.iLayerNum; ++i) {
        const auto& layer = frame.sLayerInfo[i];
        if (!layer.pBsBuf || !layer.pNalLengthInByte || layer.iNalCount < 1)
            return -1;
        int bytes = 0;
        for (int j = 0; j < layer.iNalCount; ++j) {
            int n = layer.pNalLengthInByte[j];
            if (n <= 0 || n > std::numeric_limits<int>::max() - bytes)
                return -1;
            bytes += n;
        }
        if (output.size() > static_cast<size_t>(std::numeric_limits<int>::max() - bytes))
            return -1;
        output.insert(output.end(), layer.pBsBuf, layer.pBsBuf + bytes);
    }
    *data = output.data();
    return static_cast<int>(output.size());
} catch (...) { return -1; }
