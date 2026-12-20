#pragma once

#include <cstdint>
#include <vector>

struct Settings {
    int codec, width, height, fps, bitrate, gop;
};

struct Encoder {
    Settings s;
    std::vector<uint8_t> bytes;
    explicit Encoder(Settings settings) : s(settings) {}
    virtual ~Encoder() = default;
    virtual bool encode(const uint8_t *nv12, bool force, int &key) = 0;
    virtual bool bitrate(int value) = 0;
};

Encoder *open_nvenc(Settings);
Encoder *open_vaapi(Settings);
