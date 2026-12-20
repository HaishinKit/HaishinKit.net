#pragma once
#include <cstdio>

namespace hkva {
// Keep every context in this bridge on one node, even when two managed
// callers initialize it concurrently. Old clients still select renderD128.
struct RenderNode {
    int number;
    char path[40]{};
    explicit RenderNode(int n) noexcept : number(n) {
        std::snprintf(path, sizeof(path), "/dev/dri/renderD%d", n);
    }
};

inline const RenderNode &renderNode(int number = 128) noexcept {
    static const RenderNode node(number);
    return node;
}
}
