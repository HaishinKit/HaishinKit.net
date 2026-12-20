#!/usr/bin/env bash
set -euo pipefail
source_dir="$(cd "$(dirname "$0")" && pwd)"
output="${1:?Specify the output path for libhkopus.dylib}"
opus="${2:?Specify the installed libopus.dylib path}"
mkdir -p "$(dirname "$output")"
xcrun clang -O2 -dynamiclib "$source_dir/Control.c" "$opus" -o "$output"
