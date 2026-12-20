#!/usr/bin/env bash
set -euo pipefail
source_dir="$(cd "$(dirname "$0")" && pwd)"
output="${1:?Specify the output path for libhkvideo.dylib}"
prefix="$(pkg-config --variable=prefix aom)"
mkdir -p "$(dirname "$output")"
# macOS uses this existing bridge for AV1 only; no HEVC/x265/libde265 dependency.
xcrun clang++ -O3 -std=c++17 -dynamiclib -DHKVIDEO_AV1_ONLY=1 -I "$prefix/include" \
    "$source_dir/encoder.cpp" "$source_dir/decoder.cpp" "$prefix/lib/libaom.dylib" -o "$output"
