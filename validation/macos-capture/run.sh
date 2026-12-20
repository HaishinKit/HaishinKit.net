#!/usr/bin/env bash
set -euo pipefail
root="$(cd "$(dirname "$0")/../.." && pwd)"
cd "$root"
out="$root/validation/macos-capture/bin/Release/net10.0"
dotnet build validation/macos-capture -c Release -p:TargetFrameworks=net10.0
bash Mixer/Devices/MacOS/capture/build.sh "$out/libhkmaccapture.dylib"
xcrun swiftc -O Mixer/Devices/MacOS/capture/Capture.swift Mixer/Devices/MacOS/capture/Desktop.swift Mixer/Devices/Desktop/macOS/ScreenSize.swift validation/macos-capture/NativeValidation.swift -o /tmp/hk-mac-capture-native-validation
/tmp/hk-mac-capture-native-validation
dotnet "$out/MacOSCaptureValidation.dll"
stub="$(mktemp -d "${TMPDIR:-/tmp}/hk-capture-stall.XXXXXX")"
trap 'rm -rf "$stub"' EXIT
xcrun clang -Wall -Wextra -Werror -dynamiclib validation/macos-capture/stall-stub.c -o "$stub/libcapture-stall.dylib"
dotnet "$out/MacOSCaptureValidation.dll" --stall "$stub/libcapture-stall.dylib"
if [[ "${1:-}" == --window ]]; then
    xcrun swiftc -O Mixer/Devices/MacOS/capture/Capture.swift Mixer/Devices/MacOS/capture/Desktop.swift Mixer/Devices/Desktop/macOS/ScreenSize.swift \
        validation/macos-capture/WindowValidation.swift -o "$stub/window"
    "$stub/window"
fi
