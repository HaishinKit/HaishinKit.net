#if defined(_WIN32)
#define HKVPX_EXPORT __declspec(dllexport)
#else
#define HKVPX_EXPORT __attribute__((visibility("default")))
#endif

#include <stdint.h>
#include <stdlib.h>
#include <string.h>
#include <vpx/vp8cx.h>
#include <vpx/vp8dx.h>
#include <vpx/vpx_decoder.h>
#include <vpx/vpx_encoder.h>

typedef struct {
    vpx_codec_ctx_t codec;
    vpx_image_t image;
    vpx_codec_enc_cfg_t config;
    vpx_enc_frame_flags_t next_flags;
    vpx_codec_iter_t iterator;
} encoder;

static encoder *create_encoder(unsigned width, unsigned height, unsigned fps,
                               unsigned bitrate, int vp8, int *error)
{
    encoder *state = calloc(1, sizeof(*state));
    vpx_codec_iface_t *iface = vp8 ? vpx_codec_vp8_cx() : vpx_codec_vp9_cx();
    vpx_codec_enc_cfg_t config;
    if (!state || !vpx_img_alloc(&state->image, VPX_IMG_FMT_I420, width, height, 32)) {
        *error = VPX_CODEC_MEM_ERROR;
        free(state);
        return NULL;
    }

    *error = vpx_codec_enc_config_default(iface, &config, 0);
    if (*error != VPX_CODEC_OK)
        goto fail;
    config.g_w = width;
    config.g_h = height;
    config.g_timebase.num = 1;
    config.g_timebase.den = 10000000;
    config.g_threads = 4;
    config.g_lag_in_frames = 0;
    config.rc_end_usage = VPX_CBR;
    config.rc_target_bitrate = bitrate;
    config.kf_max_dist = 2 * fps;

    *error = vpx_codec_enc_init(&state->codec, iface, &config, 0);
    if (*error != VPX_CODEC_OK)
        goto fail;
    *error = vpx_codec_control(&state->codec, VP8E_SET_CPUUSED, 6);
    if (!vp8 && *error == VPX_CODEC_OK)
        *error = vpx_codec_control(&state->codec, VP9E_SET_ROW_MT, 1);
    if (!vp8 && *error == VPX_CODEC_OK)
        *error = vpx_codec_control(&state->codec, VP9E_SET_COLOR_SPACE, VPX_CS_BT_601);
    if (*error == VPX_CODEC_OK) {
        state->config = config;
        return state;
    }
    vpx_codec_destroy(&state->codec);
fail:
    vpx_img_free(&state->image);
    free(state);
    return NULL;
}

HKVPX_EXPORT encoder *vpx_encoder_create(unsigned width, unsigned height,
                                                  unsigned fps, unsigned bitrate, int *error)
{
    return create_encoder(width, height, fps, bitrate, 0, error);
}

HKVPX_EXPORT encoder *vpx_encoder_create_vp8(unsigned width, unsigned height,
                                                      unsigned fps, unsigned bitrate, int *error)
{
    return create_encoder(width, height, fps, bitrate, 1, error);
}

HKVPX_EXPORT int vpx_encoder_encode(encoder *state, const uint8_t *nv12,
                                             int64_t timestamp, uint32_t duration)
{
    vpx_image_t *image = &state->image;
    unsigned width = image->d_w;
    unsigned height = image->d_h;
    for (unsigned y = 0; y < height; ++y)
        memcpy(image->planes[0] + y * image->stride[0], nv12 + y * width, width);
    const uint8_t *uv = nv12 + width * height;
    for (unsigned y = 0; y < height / 2; ++y) {
        uint8_t *u = image->planes[1] + y * image->stride[1];
        uint8_t *v = image->planes[2] + y * image->stride[2];
        for (unsigned x = 0; x < width / 2; ++x) {
            u[x] = uv[y * width + 2 * x];
            v[x] = uv[y * width + 2 * x + 1];
        }
    }
    state->iterator = NULL;
    int result = vpx_codec_encode(&state->codec, image, timestamp, duration,
                                  state->next_flags, VPX_DL_REALTIME);
    if (result == VPX_CODEC_OK)
        state->next_flags = 0;
    return result;
}

HKVPX_EXPORT const void *vpx_encoder_next(encoder *state, size_t *size,
                                                   int64_t *timestamp, int *keyframe)
{
    const vpx_codec_cx_pkt_t *packet;
    while ((packet = vpx_codec_get_cx_data(&state->codec, &state->iterator)) != NULL) {
        if (packet->kind == VPX_CODEC_CX_FRAME_PKT) {
            *size = packet->data.frame.sz;
            *timestamp = packet->data.frame.pts;
            *keyframe = (packet->data.frame.flags & VPX_FRAME_IS_KEY) != 0;
            return packet->data.frame.buf;
        }
    }
    return NULL;
}

HKVPX_EXPORT int hkvpx_encoder_feedback_version(void)
{
    return 1;
}

HKVPX_EXPORT int hkvpx_encoder_set_bitrate(encoder *state, unsigned bitrate)
{
    vpx_codec_enc_cfg_t config = state->config;
    config.rc_target_bitrate = bitrate;
    int result = vpx_codec_enc_config_set(&state->codec, &config);
    if (result == VPX_CODEC_OK)
        state->config = config;
    return result;
}

HKVPX_EXPORT unsigned hkvpx_encoder_get_bitrate(const encoder *state)
{
    return state->codec.config.enc->rc_target_bitrate;
}

HKVPX_EXPORT void hkvpx_encoder_request_keyframe(encoder *state)
{
    state->next_flags |= VPX_EFLAG_FORCE_KF;
}

HKVPX_EXPORT void vpx_encoder_destroy(encoder *state)
{
    vpx_codec_destroy(&state->codec);
    vpx_img_free(&state->image);
    free(state);
}

typedef struct {
    vpx_codec_ctx_t codec;
    vpx_codec_iter_t iterator;
    vpx_codec_iface_t *iface;
    int size_limit_exceeded;
} decoder;

enum { HKVPX_SIZE_LIMIT_EXCEEDED = -1 };

/* A VP9 inter frame can change the coded size without a keyframe. Bound its
 * allocation even when peek_stream_info has no dimensions for the frame. */
static int get_decoder_buffer(void *priv, size_t min_size, vpx_codec_frame_buffer_t *buffer)
{
    decoder *state = priv;
    if (min_size > 8u * 1024 * 1024) {
        state->size_limit_exceeded = 1;
        return -1;
    }
    buffer->data = calloc(1, min_size);
    if (!buffer->data)
        return -1;
    buffer->size = min_size;
    buffer->priv = buffer->data;
    return 0;
}

static int release_decoder_buffer(void *priv, vpx_codec_frame_buffer_t *buffer)
{
    (void)priv;
    free(buffer->data);
    buffer->data = NULL;
    buffer->size = 0;
    buffer->priv = NULL;
    return 0;
}

static int within_decode_size(unsigned width, unsigned height)
{
    return width <= 4096 && height <= 4096 && ((width + 15) / 16) * ((height + 15) / 16) <= 8160;
}

HKVPX_EXPORT decoder *hkvpx_decoder_create(int vp8)
{
    decoder *state = calloc(1, sizeof(*state));
    if (!state)
        return NULL;
    vpx_codec_dec_cfg_t config = { 4, 0, 0 };
    state->iface = vp8 ? vpx_codec_vp8_dx() : vpx_codec_vp9_dx();
    if (vpx_codec_dec_init(&state->codec, state->iface, &config, 0) == VPX_CODEC_OK) {
        if (vp8 || vpx_codec_set_frame_buffer_functions(&state->codec, get_decoder_buffer,
                                                         release_decoder_buffer, state) == VPX_CODEC_OK)
            return state;
        vpx_codec_destroy(&state->codec);
    }
    free(state);
    return NULL;
}

HKVPX_EXPORT int hkvpx_decoder_push(decoder *state, const uint8_t *data, unsigned length)
{
    state->iterator = NULL;
    vpx_codec_stream_info_t info = { sizeof(info), 0, 0, 0 };
    if (vpx_codec_peek_stream_info(state->iface, data, length, &info) == VPX_CODEC_OK &&
        !within_decode_size(info.w, info.h))
        return HKVPX_SIZE_LIMIT_EXCEEDED;
    state->size_limit_exceeded = 0;
    int result = vpx_codec_decode(&state->codec, data, length, NULL, 0);
    return state->size_limit_exceeded ? HKVPX_SIZE_LIMIT_EXCEEDED : result;
}

HKVPX_EXPORT int hkvpx_decoder_next(decoder *state, unsigned *width, unsigned *height,
                                            uint8_t **planes, int *strides)
{
    vpx_image_t *image = vpx_codec_get_frame(&state->codec, &state->iterator);
    if (!image)
        return 0;
    if (image->fmt != VPX_IMG_FMT_I420 || !within_decode_size(image->d_w, image->d_h))
        return -1;
    *width = image->d_w;
    *height = image->d_h;
    for (int plane = 0; plane < 3; plane++) {
        planes[plane] = image->planes[plane];
        strides[plane] = image->stride[plane];
    }
    return 1;
}

HKVPX_EXPORT int hkvpx_decoder_next_frame(decoder *state, unsigned *width, unsigned *height,
                                            uint8_t **planes, int *strides, int *full_range, int *matrix)
{
    vpx_image_t *image = vpx_codec_get_frame(&state->codec, &state->iterator);
    if (!image)
        return 0;
    if (image->fmt != VPX_IMG_FMT_I420 || !within_decode_size(image->d_w, image->d_h))
        return -1;
    *full_range = image->range == VPX_CR_FULL_RANGE;
    switch (image->cs) {
    case VPX_CS_UNKNOWN:
    case VPX_CS_BT_601:
    case VPX_CS_SMPTE_170: *matrix = 0; break;
    case VPX_CS_BT_709: *matrix = 1; break;
    default: return -1;
    }
    *width = image->d_w;
    *height = image->d_h;
    for (int plane = 0; plane < 3; plane++) {
        planes[plane] = image->planes[plane];
        strides[plane] = image->stride[plane];
    }
    return 1;
}

HKVPX_EXPORT void hkvpx_decoder_destroy(decoder *state)
{
    vpx_codec_destroy(&state->codec);
    free(state);
}
