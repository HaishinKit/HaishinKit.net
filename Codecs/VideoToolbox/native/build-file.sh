#!/usr/bin/env bash
set -euo pipefail
source_dir="$(cd "$(dirname "$0")" && pwd)"
output="${1:?Specify the output path for libhkvtfile.dylib}"
minimum="${MACOSX_DEPLOYMENT_TARGET:-15.5}"
arch="${ARCHS:-$(uname -m)}"
mkdir -p "$(dirname "$output")"
xcrun clang++ -std=c++17 -fobjc-arc -dynamiclib -arch "$arch" -mmacosx-version-min="$minimum" \
    "$source_dir/FileDecoder.mm" -framework Foundation -framework VideoToolbox \
    -framework CoreVideo -framework CoreMedia -install_name @loader_path/libhkvtfile.dylib -o "$output"
