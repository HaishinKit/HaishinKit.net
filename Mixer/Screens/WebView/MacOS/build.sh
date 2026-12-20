#!/usr/bin/env bash
set -euo pipefail
source_dir="$(cd "$(dirname "$0")" && pwd)"
output="${1:?Specify the output path for libhkwebkit.dylib}"
minimum="${MACOSX_DEPLOYMENT_TARGET:-15.5}"
arch="${ARCHS:-$(uname -m)}"
mkdir -p "$(dirname "$output")"
xcrun swiftc -swift-version 5 -target "$arch-apple-macos$minimum" -O -emit-library -module-name HKWebKit \
    "$source_dir/BrowserCapture.swift" -o "$output"
install_name_tool -id '@loader_path/libhkwebkit.dylib' "$output"
