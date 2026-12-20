#!/usr/bin/env bash
set -euo pipefail
source_dir="$(cd "$(dirname "$0")" && pwd)"
output="${1:?Specify the output path for libhkmacaudio.dylib}"
mkdir -p "$(dirname "$output")"
xcrun swiftc -O -emit-library -module-name HKMacAudio "$source_dir/Audio.swift" -o "$output"
