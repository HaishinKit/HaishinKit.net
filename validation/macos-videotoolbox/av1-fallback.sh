#!/usr/bin/env bash
# Exercise real libaom fallback even on a Mac with no AV1 hardware.
set -euo pipefail
root="$(cd "$(dirname "$0")/../.." && pwd)"
out="$(mktemp -d "${TMPDIR:-/tmp}/hk-av1-fallback.XXXXXX")"
trap 'rm -rf "$out"' EXIT
xcrun clang -dynamiclib -x c - -o "$out/libhkvt.dylib" <<'EOF'
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
int hk_vt_surface_supported(void) { return 1; }
int hk_vt_decoder_av1_supported(void) { return 1; }
void *hk_vt_decoder_create_av1(const uint8_t *config, int len, int w, int h, int matrix, int hlg) {
    if (w != 160 || h != 96 || len < 6 || config[0] != 0x81 || config[4] != 0x0a ||
        config[2] != (hlg ? 0x4c : 0x0c) || matrix != (hlg ? 9 : 2)) abort();
    printf("session refused %s\n", hlg ? "HLG" : "SDR");
    return NULL;
}
void hk_vt_decoder_destroy(void) { abort(); }
void hk_vt_decoder_push(void) { abort(); }
void hk_vt_decoder_drain(void) { abort(); }
void hk_vt_decoder_next(void) { abort(); }
void hk_vt_free(void) { abort(); }
EOF
dotnet build "$root/validation/macos-videotoolbox" -c Release --artifacts-path "$out/artifacts" -p:NuGetAudit=false
DYLD_LIBRARY_PATH="$out:${1:?Pass the directory with libhkvideo.dylib and libhkaom.dylib}" dotnet \
    "$out/artifacts/bin/MacOSVideoToolboxValidation/release/MacOSVideoToolboxValidation.dll" --av1 | tee "$out/result"
for mode in SDR HLG; do
    test "$(grep -c "session refused $mode" "$out/result")" = 2
    test "$(grep -c "PASS AV1 $mode via libaom" "$out/result")" = 2
done
DYLD_LIBRARY_PATH="$out:$1" dotnet \
    "$out/artifacts/bin/MacOSVideoToolboxValidation/release/MacOSVideoToolboxValidation.dll" --av1-gpu-fallback
