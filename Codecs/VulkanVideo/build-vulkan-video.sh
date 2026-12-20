#!/usr/bin/env bash
# Build the optional Linux Vulkan Video encoder with the Windows build's pinned sources.
set -euo pipefail
out=${1:?Usage: build-vulkan-video.sh OUTPUT_DIRECTORY}
src=$(dirname "$0")
mkdir -p "$out"

checkout() {
    local dir=$1 repo=$2 revision=$3
    if [[ ! -d "$dir/.git" ]]; then
        git init -q "$dir"
    fi
    if ! git -C "$dir" rev-parse --verify HEAD >/dev/null 2>&1; then
        git -C "$dir" fetch --depth 1 "https://github.com/$repo.git" "$revision"
        git -C "$dir" checkout --quiet --detach "$revision"
    fi
    if [[ $(git -C "$dir" rev-parse HEAD) != "$revision" ]]; then
        echo "Unexpected revision in $dir" >&2
        exit 1
    fi
}

pyro="$out/pyroenc"
headers="$out/vulkan-header"
checkout "$pyro" HansKristian-Work/pyroenc 296709361f743abf8263fff0636d481ec810e65c
checkout "$headers" KhronosGroup/Vulkan-Headers 8864cdc896bbc2a9b6eb36b3218fc9ef57908d77
patch=$(cd "$src" && pwd)/pyroenc_hlg.patch
if ! git -C "$pyro" apply --unidiff-zero --reverse --check "$patch" 2>/dev/null; then
    git -C "$pyro" apply --unidiff-zero "$patch"
fi
"${CXX:-c++}" -std=c++17 -O2 -DNDEBUG -fPIC -fvisibility=hidden -shared -Wl,-z,defs \
    -I"$pyro" -I"$headers/include" "$src/vulkan_video.cpp" "$pyro/pyroenc.cpp" \
    -ldl -o "$out/libhkvulkanvideo.so"
cp "$pyro/LICENSE" "$out/pyroenc.LICENSE"
cat "$headers/LICENSES/"{Apache-2.0,MIT}.txt > "$out/Vulkan-Headers.LICENSE"
