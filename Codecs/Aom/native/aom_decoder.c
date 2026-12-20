#include <stdint.h>
#include <stdlib.h>
#include <aom/aom_decoder.h>
#include <aom/aomdx.h>

#ifdef _WIN32
#define HK_EXPORT __declspec(dllexport)
#else
#define HK_EXPORT __attribute__((visibility("default")))
#endif

typedef struct {
    aom_codec_ctx_t codec;
    aom_codec_iter_t iterator;
} decoder;

HK_EXPORT decoder *hkaom_decoder_create(void)
{
    decoder *state = calloc(1, sizeof(*state));
    if (!state)
        return NULL;
    aom_codec_dec_cfg_t config = { 4, 0, 0, 1 };
    if (aom_codec_dec_init(&state->codec, aom_codec_av1_dx(), &config, 0) == AOM_CODEC_OK)
        return state;
    free(state);
    return NULL;
}

HK_EXPORT int hkaom_decoder_push(decoder *state, const uint8_t *data, unsigned length)
{
    state->iterator = NULL;
    return aom_codec_decode(&state->codec, data, length, NULL);
}

static void frame_planes(aom_image_t *image, unsigned *width, unsigned *height, uint8_t **planes, int *strides)
{
    *width = image->d_w;
    *height = image->d_h;
    for (int plane = 0; plane < 3; plane++) {
        planes[plane] = image->planes[plane];
        strides[plane] = image->stride[plane];
    }
}

#ifndef HK_AOM_HLG_ONLY
HK_EXPORT int hkaom_decoder_next_frame(decoder *state, unsigned *width, unsigned *height,
                                            uint8_t **planes, int *strides, int *full_range, int *matrix)
{
    aom_image_t *image = aom_codec_get_frame(&state->codec, &state->iterator);
    if (!image)
        return 0;
    if (image->fmt != AOM_IMG_FMT_I420)
        return -1;
    *full_range = image->range == AOM_CR_FULL_RANGE;
    switch (image->mc) {
    case AOM_CICP_MC_UNSPECIFIED:
    case AOM_CICP_MC_BT_470_B_G:
    case AOM_CICP_MC_BT_601: *matrix = 0; break;
    case AOM_CICP_MC_BT_709: *matrix = 1; break;
    default: return -1;
    }
    frame_planes(image, width, height, planes, strides);
    return 1;
}

#endif

HK_EXPORT int hkaom_decoder_next_hlg_frame(decoder *state, unsigned *width, unsigned *height,
                                                     uint8_t **planes, int *strides)
{
    aom_image_t *image = aom_codec_get_frame(&state->codec, &state->iterator);
    if (!image)
        return 0;
    if (image->fmt != AOM_IMG_FMT_I42016 || image->bit_depth != 10 ||
        image->range != AOM_CR_STUDIO_RANGE || image->cp != AOM_CICP_CP_BT_2020 ||
        image->tc != AOM_CICP_TC_HLG || image->mc != AOM_CICP_MC_BT_2020_NCL || image->monochrome)
        return -1;
    frame_planes(image, width, height, planes, strides);
    return 1;
}

HK_EXPORT void hkaom_decoder_destroy(decoder *state)
{
    aom_codec_destroy(&state->codec);
    free(state);
}
