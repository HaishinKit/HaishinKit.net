// Exercise the actual copy and poll paths without opening a physical camera.
#include "../../Mixer/Devices/V4L2/native/v4l2.cpp"
#include <array>
#include <cassert>
#include <cstdio>

#ifdef HK_V4L2_JPEG
#include <cstdlib>

// Generate the common camera 4:2:2 and 4:2:0 layouts, with black/white luma
// and non-neutral chroma so range errors and swapped UV are both visible.
void testJpeg(int verticalSampling)
{
    jpeg_compress_struct encoder{};
    jpeg_error_mgr error{};
    encoder.err = jpeg_std_error(&error);
    jpeg_create_compress(&encoder);
    unsigned char* bytes = nullptr;
    unsigned long size = 0;
    jpeg_mem_dest(&encoder, &bytes, &size);
    encoder.image_width = encoder.image_height = 16;
    encoder.input_components = 3;
    encoder.in_color_space = JCS_YCbCr;
    jpeg_set_defaults(&encoder);
    jpeg_set_quality(&encoder, 100, TRUE);
    encoder.comp_info[0].v_samp_factor = verticalSampling;
    jpeg_start_compress(&encoder, TRUE);
    uint8_t line[16 * 3];
    JSAMPROW row = line;
    for (int y = 0; y < 16; ++y) {
        for (int x = 0; x < 16; ++x) {
            line[x * 3] = x < 8 ? 0 : 255;
            line[x * 3 + 1] = verticalSampling == 1 && y % 2 ? 128 : 64;
            line[x * 3 + 2] = 192;
        }
        jpeg_write_scanlines(&encoder, &row, 1);
    }
    jpeg_finish_compress(&encoder);
    jpeg_destroy_compress(&encoder);

    Camera camera;
    auto& p = camera.layout;
    p.pixelformat = V4L2_PIX_FMT_MJPEG;
    p.width = p.height = 16;
    p.colorspace = V4L2_COLORSPACE_JPEG;
    assert(selectFormat(0, p.pixelformat) == p.pixelformat);
    assert(selectFormat(p.pixelformat, V4L2_PIX_FMT_YUYV) == V4L2_PIX_FMT_YUYV);
    assert(selectFormat(V4L2_PIX_FMT_NV12, p.pixelformat) == V4L2_PIX_FMT_NV12);
    assert(validLayout(p)); // compressed buffers have no bytesperline
    std::array<uint8_t, 16 * 16 * 3 / 2> output{};
    assert(hk_v4l2_read(&camera, output.data(), output.size() - 1) == -EINVAL);
    p.width = 15;
    assert(convert(p, bytes, size, output.data()) == -EINVAL);
    p.width = 8194;
    assert(convert(p, bytes, size, output.data()) == -EINVAL);
    p.width = 14;
    assert(convert(p, bytes, size, output.data()) == 0);
    p.width = 16;
    bytes[0] = 0;
    assert(convert(p, bytes, size, output.data()) == 0);
    bytes[0] = 0xff;
    for (unsigned length : {0u, 3u, unsigned(size / 2), unsigned(size - 2)})
        assert(convert(p, bytes, length, output.data()) == 0);
    assert(convert(p, bytes, size, output.data()) == 1);
    for (unsigned i = 0; i < 256; ++i)
        assert(output[i] == (i % 16 < 8 ? 16 : 235));
    for (unsigned i = 256; i < output.size(); i += 2) {
        assert(std::abs(output[i] - (verticalSampling == 1 ? 100 : 72)) <= 1);
        assert(std::abs(output[i + 1] - 185) <= 1);
    }
    std::free(bytes);
}
#endif

int main()
{
#ifdef HK_V4L2_JPEG
    testJpeg(1);
    testJpeg(2);
    std::puts("MJPEG 4:2:2 / 4:2:0, range, format selection, corruption and recovery passed.");
#else
    assert(selectFormat(0, V4L2_PIX_FMT_MJPEG) == 0);
#endif
    Camera camera;
    auto& p = camera.layout;
    p.width = 4;
    p.height = 2;
    p.pixelformat = V4L2_PIX_FMT_NV12;
    p.bytesperline = 6;
    const uint8_t padded[] = {16, 17, 18, 19, 0, 0, 20, 21, 22, 23, 0, 0, 95, 145, 120, 132};
    using Pixels = std::array<uint8_t, 12>;
    Pixels expected = {16, 17, 18, 19, 20, 21, 22, 23, 95, 145, 120, 132};
    Pixels output{};
    assert(convert(p, padded, sizeof padded, output.data()) == 1 && output == expected);
    assert(convert(p, padded, sizeof padded - 1, output.data()) == -EMSGSIZE);

    p.pixelformat = V4L2_PIX_FMT_YUYV;
    p.bytesperline = 10;
    const uint8_t yuyv[] = {16, 90, 17, 150, 18, 119, 19, 130, 0, 0,
                            20, 100, 21, 140, 22, 120, 23, 134};
    output.fill(0);
    assert(convert(p, yuyv, sizeof yuyv, output.data()) == 1 && output == expected);
    assert(convert(p, yuyv, sizeof yuyv - 1, output.data()) == -EMSGSIZE);
    p.pixelformat = V4L2_PIX_FMT_UYVY;
    const uint8_t uyvy[] = {90, 16, 150, 17, 119, 18, 130, 19, 0, 0,
                            100, 20, 140, 21, 120, 22, 134, 23};
    output.fill(0);
    assert(convert(p, uyvy, sizeof uyvy, output.data()) == 1 && output == expected);

    p.pixelformat = V4L2_PIX_FMT_NV12;
    p.bytesperline = 4;
    p.quantization = V4L2_QUANTIZATION_FULL_RANGE;
    Pixels full = {0, 255, 0, 255, 255, 0, 255, 0, 0, 255, 128, 128};
    Pixels limited = {16, 235, 16, 235, 235, 16, 235, 16, 16, 240, 128, 128};
    assert(convert(p, full.data(), full.size(), output.data()) == 1 && output == limited);

    int ends[2];
    assert(pipe(ends) == 0);
    camera.fd = ends[0];
    assert(hk_v4l2_read(&camera, output.data(), output.size() - 1) == -EINVAL);
    assert(hk_v4l2_read(&camera, output.data(), output.size()) == 0);
    close(ends[1]);
    assert(hk_v4l2_read(&camera, output.data(), output.size()) == -EIO);
    std::puts("NV12, YUYV, UYVY, padding, range, truncation, poll timeout and disconnect passed.");
}
