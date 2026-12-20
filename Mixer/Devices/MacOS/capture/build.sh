#!/usr/bin/env bash
set -euo pipefail
source_dir="$(cd "$(dirname "$0")" && pwd)"
output="${1:?Specify output path for libhkmaccapture.dylib}"
mkdir -p "$(dirname "$output")"
xcrun swiftc -target "$(uname -m)-apple-macosx${MACOSX_DEPLOYMENT_TARGET:-27.2}" -O -emit-library -module-name HKMacCapture "$source_dir/Capture.swift" "$source_dir/Desktop.swift" "$source_dir/../../Desktop/macOS/ScreenSize.swift" -o "$output"
