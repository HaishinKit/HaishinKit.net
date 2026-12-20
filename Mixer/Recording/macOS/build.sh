#!/usr/bin/env bash
set -euo pipefail
source_dir="$(cd "$(dirname "$0")" && pwd)"
output="${1:?Specify output path for libhkmp4.dylib}"
mkdir -p "$(dirname "$output")"
xcrun swiftc -target "$(uname -m)-apple-macosx27.2" -O -emit-library -module-name HKMp4 "$source_dir/Recording.swift" -o "$output"
