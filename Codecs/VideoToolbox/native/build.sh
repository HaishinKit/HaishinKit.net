#!/usr/bin/env bash
set -euo pipefail

source_dir="$(cd "$(dirname "$0")" && pwd)"
output="${1:?Specify the output path for libhkvt.dylib}"
mkdir -p "$(dirname "$output")"
xcrun swiftc -O -emit-library -module-name HKVideoToolbox \
    "$source_dir/AnnexB.swift" "$source_dir/Encoder.swift" "$source_dir/Decoder.swift" "$source_dir/ReorderDepth.swift" "$source_dir/Surfaces.swift" -o "$output"
