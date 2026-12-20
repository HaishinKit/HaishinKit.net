#!/usr/bin/env bash
set -euo pipefail
source_dir="$(cd "$(dirname "$0")" && pwd)"
output="${1:?Specify the output path for libhkaac.dylib}"
mkdir -p "$(dirname "$output")"
xcrun swiftc -O -emit-library -module-name HKAAC "$source_dir/Encoder.swift" "$source_dir/Decoder.swift" -o "$output"
