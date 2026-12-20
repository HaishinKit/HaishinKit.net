// Link with libhkscreen. No desktop, user permission or live PipeWire server required.
#include "../../Mixer/Devices/Desktop/native/monitor_canvas.h"
#include <cassert>
#include <cstdio>

using Frame = int (*)(const void*, int, int, int);
extern "C" int hk_screen_capture(int, int, Frame, char*, int);
extern "C" int hk_screen_capture_v2(int, int, Frame, const char*, void (*)(const char*), char*, int);

int main() {
    // The old ABI and both new picker modes must honour cancellation before
    // creating any portal object or consuming a restore token.
    char error[128];
    auto stop = [](const void*, int, int, int) { return 0; };
    assert(hk_screen_capture(1, 30, stop, error, sizeof error) == 0 && !*error);
    for (int mode : {0, 1})
        assert(hk_screen_capture_v2(mode, 30, stop, "unused", [](const char*) { assert(false); },
                                    error, sizeof error) == 0 && !*error);

    hk::MonitorCanvas canvas;
    canvas.count = 2;
    auto& a = canvas.tiles[0];
    auto& b = canvas.tiles[1];
    a.positioned = b.positioned = true;
    a.x = -2;
    b.y = -1;
    a.logicalWidth = a.logicalHeight = 2;
    uint8_t first[4 * 20] = {}, second[2 * 8];
    std::memset(second, 9, sizeof second);
    // 2x scaled monitor with padding and a negative origin.
    first[0] = 1;
    first[8] = 2;
    first[40] = 3;
    first[48] = 4;
    assert(canvas.update(0, first, 4, 4, 20));
    assert(!canvas.ready());
    canvas.count = 1;
    assert(canvas.ready() && canvas.compose() && canvas.width == 2 && canvas.height == 2);
    assert(!canvas.update(0, first, 8192, 4320, 8192 * 4));
    canvas.count = 2;
    assert(canvas.update(1, second, 2, 2, 8));
    assert(canvas.ready() && canvas.dirty && canvas.compose());
    assert(!canvas.dirty && canvas.width == 4 && canvas.height == 3);
    auto pixel = [&](int x, int y) { return canvas.pixels[(y * canvas.width + x) * 4]; };
    assert(pixel(0, 0) == 0 && pixel(2, 0) == 9 && pixel(3, 2) == 0);
    assert(pixel(0, 1) == 1 && pixel(1, 1) == 2 && pixel(0, 2) == 3 && pixel(1, 2) == 4);

    b.positioned = false;
    assert(canvas.update(1, first, 4, 4, 20) && canvas.compose());
    assert(canvas.width == 6 && canvas.height == 4 && pixel(1, 1) == 4 && pixel(2, 0) == 1);
    b.positioned = true;
    b.x = a.x;
    b.y = a.y;
    assert(canvas.compose() && canvas.width == 6);
    a.x = INT32_MIN;
    b.x = INT32_MAX;
    assert(canvas.compose() && canvas.width == 6);
    assert(!canvas.update(0, first, 4, 4, 12));
    assert(!canvas.update(0, first, INT32_MAX, INT32_MAX, 0));
    a.logicalWidth = a.logicalHeight = 8192;
    assert(!canvas.update(0, first, 4, 4, 20));
    std::puts("PASS portal ABI cancellation, layout, scaling, stride, resize, fallback and bounds");
}
