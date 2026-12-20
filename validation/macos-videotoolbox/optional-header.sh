#!/usr/bin/env bash
set -euo pipefail
root="$(cd "$(dirname "$0")/../.." && pwd)"
out="$(mktemp -d "${TMPDIR:-/tmp}/hk-vt-optional.XXXXXX")"
trap 'rm -rf "$out"' EXIT
xcrun clang -Wall -Wextra -Werror -dynamiclib \
    "$root/validation/macos-videotoolbox/optional-header-stub.c" -o "$out/libhkvt-test.dylib"
dotnet build "$root/validation/macos-videotoolbox/MacOSVideoToolboxValidation.csproj" -c Release --nologo
validation="$root/validation/macos-videotoolbox/bin/Release/net10.0/MacOSVideoToolboxValidation.dll"
env -u HK_VT_TEST_DROP_PROBE dotnet "$validation" --optional-header "$out/libhkvt-test.dylib"
HK_VT_TEST_DROP_PROBE=1 dotnet "$validation" --optional-header "$out/libhkvt-test.dylib"
