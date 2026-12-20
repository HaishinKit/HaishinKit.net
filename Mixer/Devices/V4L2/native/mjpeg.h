#pragma once

#include <csetjmp>
#include <cstdint>
#include <cstdio>
#include <dlfcn.h>
#include <jpeglib.h>

namespace {
// Keep raw capture and virtual camera output usable without the JPEG runtime.
// libjpeg-turbo targets ABI 6b by default, or ABI 8 on e.g. Ubuntu.
struct JpegApi {
    void* library = dlopen(JPEG_LIB_VERSION == 80 ? "libjpeg.so.8" : "libjpeg.so.62", RTLD_NOW | RTLD_LOCAL);
    template<class T> T symbol(const char* name) const {
        return library ? reinterpret_cast<T>(dlsym(library, name)) : nullptr;
    }
    decltype(&jpeg_std_error) errors = symbol<decltype(errors)>("jpeg_std_error");
    decltype(&jpeg_CreateDecompress) create = symbol<decltype(create)>("jpeg_CreateDecompress");
    decltype(&jpeg_destroy_decompress) destroy = symbol<decltype(destroy)>("jpeg_destroy_decompress");
    decltype(&jpeg_mem_src) source = symbol<decltype(source)>("jpeg_mem_src");
    decltype(&jpeg_read_header) header = symbol<decltype(header)>("jpeg_read_header");
    decltype(&jpeg_start_decompress) start = symbol<decltype(start)>("jpeg_start_decompress");
    decltype(&jpeg_read_scanlines) read = symbol<decltype(read)>("jpeg_read_scanlines");
    decltype(&jpeg_finish_decompress) finish = symbol<decltype(finish)>("jpeg_finish_decompress");
    ~JpegApi() { if (library) dlclose(library); }
};

const JpegApi& jpegApi()
{
    static const JpegApi api;
    return api;
}

bool jpegAvailable()
{
    const auto& api = jpegApi();
    return api.errors && api.create && api.destroy && api.source && api.header &&
           api.start && api.read && api.finish;
}

struct JpegError : jpeg_error_mgr {
    std::jmp_buf jump;
    static void fail(j_common_ptr info) {
        std::longjmp(static_cast<JpegError*>(info->err)->jump, 1);
    }
    static void message(j_common_ptr info, int level) {
        // libjpeg may otherwise silently complete truncated frames with a synthetic EOI.
        if (level < 0) fail(info);
    }
};

// Keep mutable decoder state in the caller. No C++ destructors may be skipped by longjmp.
int decodeJpeg(jpeg_decompress_struct& image, JpegError& error, unsigned width, unsigned height,
               const uint8_t* source, unsigned length, uint8_t* output)
{
    const auto& api = jpegApi();
    image.err = api.errors(&error);
    error.error_exit = JpegError::fail;
    error.emit_message = JpegError::message;
    if (setjmp(error.jump)) return 0;

    api.create(&image, JPEG_LIB_VERSION, sizeof image);
    api.source(&image, source, length);
    if (api.header(&image, TRUE) != JPEG_HEADER_OK ||
        image.image_width != width || image.image_height != height ||
        image.jpeg_color_space != JCS_YCbCr || image.data_precision != 8 ||
        image.progressive_mode || image.comps_in_scan != image.num_components)
        return 0;

    // Camera JPEG is full-range BT.601. Decode just two rows at a time, reducing
    // each 2x2 chroma block to one interleaved limited-range NV12 pair.
    image.out_color_space = JCS_YCbCr;
    image.do_fancy_upsampling = FALSE;
    if (!api.start(&image) || image.output_components != 3 ||
        image.output_width != width || image.output_height != height)
        return 0;
    auto rows = image.mem->alloc_sarray(reinterpret_cast<j_common_ptr>(&image),
                                        JPOOL_IMAGE, width * 3, 2);
    auto* uv = output + width * height;
    for (unsigned y = 0; y < height; y += 2) {
        for (unsigned row = 0; row < 2; ++row) {
            if (api.read(&image, rows + row, 1) != 1) return 0;
            for (unsigned x = 0; x < width; ++x)
                output[(y + row) * width + x] = 16 + (rows[row][3 * x] * 219 + 127) / 255;
        }
        for (unsigned x = 0; x < width * 3; x += 6) {
            for (unsigned c = x + 1; c <= x + 2; ++c) {
                int sum = rows[0][c] + rows[0][c + 3] + rows[1][c] + rows[1][c + 3];
                *uv++ = 16 + (sum * 224 + 510) / 1020;
            }
        }
    }
    return api.finish(&image) ? 1 : 0;
}

int convertJpeg(unsigned width, unsigned height, const uint8_t* source, unsigned length, uint8_t* output)
{
    if (!jpegAvailable() || !length) return 0;
    jpeg_decompress_struct image{};
    JpegError error{};
    int result = decodeJpeg(image, error, width, height, source, length, output);
    jpegApi().destroy(&image);
    return result;
}
}
