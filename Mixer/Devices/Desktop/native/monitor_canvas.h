#pragma once

#include <algorithm>
#include <array>
#include <cstdint>
#include <cstring>
#include <memory>
#include <new>

namespace hk {
// A portal's monitor positions and sizes are compositor coordinates, which may
// differ from the PipeWire pixel sizes on mixed-scale desktops.
struct MonitorCanvas {
    static constexpr int maxSources = 8;
    static constexpr int64_t maxPixels = 7680LL * 4320;
    struct Tile {
        int x = 0, y = 0, logicalWidth = 0, logicalHeight = 0;
        bool positioned = false;
        int width = 0, height = 0;
        std::unique_ptr<uint8_t[]> pixels;
        int64_t area() const { return int64_t(width) * height; }
    };
    std::array<Tile, maxSources> tiles;
    int count = 0;
    int width = 0, height = 0;
    std::unique_ptr<uint8_t[]> pixels;
    bool dirty = false;

    static bool valid(int64_t w, int64_t h) {
        return w >= 2 && h >= 2 && w <= 32768 && h <= 32768 && w * h <= maxPixels;
    }

    // Keep each monitor's last image. Static screens need not emit another
    // frame when a neighbouring monitor changes size or content.
    bool update(int index, const uint8_t* src, int w, int h, int stride) {
        if (!valid(w, h) || stride < w * 4) return false;
        auto& t = tiles[index];
        bool logical = t.logicalWidth > 0 && t.logicalHeight > 0;
        int tw = logical ? t.logicalWidth : w, th = logical ? t.logicalHeight : h;
        if (!valid(tw, th)) return false;
        if (t.width != tw || t.height != th) {
            int64_t total = int64_t(tw) * th;
            for (int i = 0; i < count; ++i)
                if (i != index) total += tiles[i].area();
            if (total > maxPixels) return false;
            t.pixels.reset(new (std::nothrow) uint8_t[tw * th * 4]);
            if (!t.pixels) return false;
            t.width = tw;
            t.height = th;
        }
        for (int y = 0; y < th; ++y) {
            auto* row = src + int64_t(y * h / th) * stride;
            auto* dst = t.pixels.get() + y * tw * 4;
            if (tw == w) std::memcpy(dst, row, tw * 4);
            else for (int x = 0; x < tw; ++x)
                std::memcpy(dst + x * 4, row + (x * w / tw) * 4, 4);
        }
        dirty = true;
        return true;
    }

    bool ready() const {
        for (int i = 0; i < count; ++i) if (!tiles[i].pixels) return false;
        return count > 0;
    }

    bool compose() {
        // Missing or overlapping coordinates (e.g. mirrored displays) must
        // not hide a selected source. Fall back to portal order in one row.
        int64_t left = INT32_MAX, top = INT32_MAX, right = INT32_MIN, bottom = INT32_MIN;
        int rowWidth = 0, rowHeight = 0;
        bool placed = true;
        for (int i = 0; i < count; ++i) {
            const auto& t = tiles[i];
            placed &= t.positioned;
            int64_t x = t.x, y = t.y;
            left = std::min(left, x);
            top = std::min(top, y);
            right = std::max(right, x + t.width);
            bottom = std::max(bottom, y + t.height);
            rowWidth += t.width;
            rowHeight = std::max(rowHeight, t.height);
            for (int j = 0; j < i; ++j) {
                const auto& u = tiles[j];
                if (x + t.width > u.x && int64_t(u.x) + u.width > x &&
                    y + t.height > u.y && int64_t(u.y) + u.height > y) placed = false;
            }
        }
        placed &= valid(right - left, bottom - top);
        int w = placed ? int(right - left) : rowWidth, h = placed ? int(bottom - top) : rowHeight;
        if (!valid(w, h)) return false;
        if (width != w || height != h) {
            pixels.reset(new (std::nothrow) uint8_t[w * h * 4]);
            if (!pixels) return false;
            width = w;
            height = h;
        }
        std::memset(pixels.get(), 0, w * h * 4);
        int offset = 0;
        for (int i = 0; i < count; ++i) {
            const auto& t = tiles[i];
            int x = placed ? int(t.x - left) : offset, y = placed ? int(t.y - top) : 0;
            for (int line = 0; line < t.height; ++line)
                std::memcpy(pixels.get() + ((y + line) * w + x) * 4,
                            t.pixels.get() + line * t.width * 4, t.width * 4);
            offset += t.width;
        }
        dirty = false;
        return true;
    }
};
}
