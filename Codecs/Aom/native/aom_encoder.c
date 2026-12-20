#include <limits.h>
#include <stdint.h>
#include <stdlib.h>
#include <aom/aom_encoder.h>
#include <aom/aomcx.h>

#ifdef _WIN32
#define HK_EXPORT __declspec(dllexport)
#else
#define HK_EXPORT __attribute__((visibility("default")))
#endif

typedef struct {
    aom_codec_ctx_t codec;
    aom_codec_enc_cfg_t config;
    aom_codec_iter_t iterator;
    aom_enc_frame_flags_t next_flags;
    unsigned width;
    unsigned height;
    aom_image_t *hlg_image;
} encoder;

static encoder *create_encoder(unsigned width, unsigned height, unsigned bitrate,
                               unsigned keyframe_interval, int hlg, int *error)
{
    // libaom stores the maximum interval in a signed int internally.
    if (keyframe_interval > INT_MAX) {
        *error = AOM_CODEC_INVALID_PARAM;
        return NULL;
    }

    aom_codec_iface_t *iface = aom_codec_av1_cx();
    aom_codec_enc_cfg_t config;
    *error = aom_codec_enc_config_default(iface, &config, AOM_USAGE_REALTIME);
    if (*error != AOM_CODEC_OK)
        return NULL;

    config.g_w = width;
    config.g_h = height;
    config.g_timebase.num = 1;
    config.g_timebase.den = 10000000;
    config.g_threads = 4;
    config.g_lag_in_frames = 0;
    config.rc_end_usage = AOM_CBR;
    config.rc_target_bitrate = bitrate;
    config.kf_max_dist = keyframe_interval;
    if (hlg) {
        config.g_bit_depth = AOM_BITS_10;
        config.g_input_bit_depth = 10;
    }

    encoder *state = calloc(1, sizeof(*state));
    if (!state) {
        *error = AOM_CODEC_MEM_ERROR;
        return NULL;
    }
    state->width = width;
    state->height = height;
    state->config = config;

    *error = aom_codec_enc_init(&state->codec, iface, &config,
                                hlg ? AOM_CODEC_USE_HIGHBITDEPTH : 0);
    if (*error == AOM_CODEC_OK) {
        *error = aom_codec_control(&state->codec, AOME_SET_CPUUSED, 10);
        if (*error == AOM_CODEC_OK)
            *error = aom_codec_control(&state->codec, AV1E_SET_ROW_MT, 1u);
        if (*error == AOM_CODEC_OK)
            *error = aom_codec_control(&state->codec, AV1E_SET_MATRIX_COEFFICIENTS,
                                       hlg ? AOM_CICP_MC_BT_2020_NCL : AOM_CICP_MC_BT_601);
        if (*error == AOM_CODEC_OK && hlg)
            *error = aom_codec_control(&state->codec, AV1E_SET_COLOR_PRIMARIES, AOM_CICP_CP_BT_2020);
        if (*error == AOM_CODEC_OK && hlg)
            *error = aom_codec_control(&state->codec, AV1E_SET_TRANSFER_CHARACTERISTICS, AOM_CICP_TC_HLG);
        if (*error == AOM_CODEC_OK && hlg)
            *error = aom_codec_control(&state->codec, AV1E_SET_COLOR_RANGE, AOM_CR_STUDIO_RANGE);
        if (*error == AOM_CODEC_OK && hlg) {
            state->hlg_image = aom_img_alloc(NULL, AOM_IMG_FMT_I42016, width, height, 1);
            if (!state->hlg_image)
                *error = AOM_CODEC_MEM_ERROR;
        }
        if (*error == AOM_CODEC_OK)
            return state;
        aom_codec_destroy(&state->codec);
    }
    free(state);
    return NULL;
}

#ifndef HK_AOM_HLG_ONLY
HK_EXPORT encoder *hk_aom_encoder_create_with_keyframe_interval(
    unsigned width, unsigned height, unsigned bitrate, unsigned keyframe_interval, int *error)
{
    return create_encoder(width, height, bitrate, keyframe_interval, 0, error);
}

#endif

HK_EXPORT encoder *hk_aom_encoder_create_hlg(
    unsigned width, unsigned height, unsigned bitrate, unsigned keyframe_interval, int *error)
{
    if (!width || !height || (width & 1) || (height & 1)) {
        *error = AOM_CODEC_INVALID_PARAM;
        return NULL;
    }
    return create_encoder(width, height, bitrate, keyframe_interval, 1, error);
}

#ifndef HK_AOM_HLG_ONLY
HK_EXPORT encoder *hk_aom_encoder_create(unsigned width, unsigned height,
                                                     unsigned fps, unsigned bitrate, int *error)
{
    if (fps > INT_MAX / 2) {
        *error = AOM_CODEC_INVALID_PARAM;
        return NULL;
    }
    return hk_aom_encoder_create_with_keyframe_interval(width, height, bitrate, 2 * fps, error);
}

#endif

// Leave existing encode signatures intact for hosts using an older SDK.
HK_EXPORT void hk_aom_encoder_request_keyframe(encoder *state)
{
    state->next_flags = AOM_EFLAG_FORCE_KF;
}

HK_EXPORT int hk_aom_encoder_set_target_bitrate(encoder *state, unsigned bitrate)
{
    if (!bitrate)
        return AOM_CODEC_INVALID_PARAM;

    aom_codec_enc_cfg_t config = state->config;
    config.rc_target_bitrate = bitrate;
    int result = aom_codec_enc_config_set(&state->codec, &config);
    if (result == AOM_CODEC_OK)
        state->config = config;
    return result;
}

static int encode_frame(encoder *state, aom_image_t *image, int64_t timestamp, uint32_t duration)
{
    state->iterator = NULL;
    int result = aom_codec_encode(&state->codec, image, timestamp, duration, state->next_flags);
    if (result == AOM_CODEC_OK)
        state->next_flags = 0;
    return result;
}

#ifndef HK_AOM_HLG_ONLY
HK_EXPORT int hk_aom_encoder_encode(encoder *state, uint8_t *nv12,
                                                int64_t timestamp, uint32_t duration)
{
    aom_image_t image;
    if (!aom_img_wrap(&image, AOM_IMG_FMT_NV12, state->width, state->height, 1, nv12))
        return AOM_CODEC_INVALID_PARAM;

    int result = encode_frame(state, &image, timestamp, duration);
    aom_img_free(&image);
    return result;
}

#endif

HK_EXPORT int hk_aom_encoder_encode_hlg(encoder *state, const uint16_t *p010,
                                                   int64_t timestamp, uint32_t duration)
{
    aom_image_t *image = state->hlg_image;
    if (!image)
        return AOM_CODEC_INVALID_PARAM;
    unsigned width = state->width;
    unsigned height = state->height;
    for (unsigned y = 0; y < height; y++) {
        uint16_t *luma = (uint16_t *)(image->planes[0] + y * image->stride[0]);
        for (unsigned x = 0; x < width; x++)
            luma[x] = p010[x] >> 6;
        p010 += width;
    }
    for (unsigned y = 0; y < height / 2; y++) {
        uint16_t *u = (uint16_t *)(image->planes[1] + y * image->stride[1]);
        uint16_t *v = (uint16_t *)(image->planes[2] + y * image->stride[2]);
        for (unsigned x = 0; x < width / 2; x++) {
            u[x] = p010[2 * x] >> 6;
            v[x] = p010[2 * x + 1] >> 6;
        }
        p010 += width;
    }

    return encode_frame(state, image, timestamp, duration);
}

HK_EXPORT const void *hk_aom_encoder_next(encoder *state, size_t *size,
                                                      int64_t *timestamp, int *keyframe)
{
    const aom_codec_cx_pkt_t *packet;
    while ((packet = aom_codec_get_cx_data(&state->codec, &state->iterator)) != NULL) {
        if (packet->kind == AOM_CODEC_CX_FRAME_PKT) {
            *size = packet->data.frame.sz;
            *timestamp = packet->data.frame.pts;
            *keyframe = (packet->data.frame.flags & AOM_FRAME_IS_KEY) != 0;
            return packet->data.frame.buf;
        }
    }
    return NULL;
}

HK_EXPORT void hk_aom_encoder_destroy(encoder *state)
{
    aom_img_free(state->hlg_image);
    aom_codec_destroy(&state->codec);
    free(state);
}
