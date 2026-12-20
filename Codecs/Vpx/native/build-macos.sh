#!/usr/bin/env bash
set -euo pipefail
source_dir="$(cd "$(dirname "$0")" && pwd)"
output="${1:?Specify the output path for libhkvpx.dylib}"
prefix="$(pkg-config --variable=prefix vpx)"
mkdir -p "$(dirname "$output")"
xcrun clang -O3 -dynamiclib -I "$prefix/include" "$source_dir/vpx_encoder.c" \
    "$prefix/lib/libvpx.dylib" -o "$output"
