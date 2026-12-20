#include <cstdint>
#include <wels/codec_api.h>

struct DecodedFrame {
    const uint8_t* y;
    const uint8_t* u;
    const uint8_t* v;
    int width;
    int height;
    int y_stride;
    int uv_stride;
    uint64_t timestamp;
};

extern "C" ISVCDecoder* hk_openh264_create()
{
    ISVCDecoder* decoder = nullptr;
    if (WelsCreateDecoder(&decoder) != 0 || !decoder)
        return nullptr;

    SDecodingParam options{};
    options.sVideoProperty.size = sizeof(options.sVideoProperty);
    options.sVideoProperty.eVideoBsType = VIDEO_BITSTREAM_AVC;
    if (decoder->Initialize(&options) != 0) {
        WelsDestroyDecoder(decoder);
        return nullptr;
    }
    return decoder;
}

extern "C" void hk_openh264_destroy(ISVCDecoder* decoder)
{
    decoder->Uninitialize();
    WelsDestroyDecoder(decoder);
}

static int read_frame(const SBufferInfo& buffer, unsigned char* const planes[3], DecodedFrame* frame)
{
    if (buffer.iBufferStatus != 1)
        return 0;
    const auto& layout = buffer.UsrData.sSystemBuffer;
    if (layout.iFormat != videoFormatI420 || !planes[0] || !planes[1] || !planes[2])
        return -1;
    *frame = {planes[0], planes[1], planes[2], layout.iWidth, layout.iHeight,
              layout.iStride[0], layout.iStride[1], buffer.uiOutYuvTimeStamp};
    return 1;
}

extern "C" int hk_openh264_decode(ISVCDecoder* decoder, const uint8_t* data,
                                  int length, uint64_t timestamp, DecodedFrame* frame)
{
    SBufferInfo buffer{};
    buffer.uiInBsTimeStamp = timestamp;
    unsigned char* planes[3]{};
    decoder->DecodeFrameNoDelay(data, length, planes, &buffer);
    return read_frame(buffer, planes, frame);
}

extern "C" int hk_openh264_drain(ISVCDecoder* decoder, int first, DecodedFrame* frame)
{
    int end_of_stream = 1;
    if (first && decoder->SetOption(DECODER_OPTION_END_OF_STREAM, &end_of_stream) != 0)
        return -1;
    SBufferInfo buffer{};
    unsigned char* planes[3]{};
    decoder->FlushFrame(planes, &buffer);
    return read_frame(buffer, planes, frame);
}
