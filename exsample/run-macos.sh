#!/usr/bin/env bash
set -euo pipefail

cd "$(dirname "$0")"
dotnet_cli="${DOTNET:-dotnet}"
if ! command -v "$dotnet_cli" >/dev/null && [[ "$dotnet_cli" == dotnet ]]; then
    dotnet_cli=/usr/local/share/dotnet/dotnet
fi
if ! command -v pkg-config >/dev/null || ! pkg-config --exists vpx aom; then
    echo "Install video dependencies: brew install pkg-config libvpx aom" >&2
    exit 1
fi
sdk_version="$(xcrun --sdk macosx --show-sdk-version)"
if (( ${sdk_version%%.*} < 27 )); then
    echo "The full macOS sample requires Xcode 27.2 or later with macOS SDK 27. Runtime target is macOS 27.2+." >&2
    exit 1
fi
opus_license="${HAISHINKIT_OPUS_LICENSE:-}"
opus="${HAISHINKIT_OPUS_DYLIB:-}"
if [[ -z "$opus" ]]; then
    opus="$(brew --prefix opus)/lib/libopus.dylib"
    opus_license="${opus_license:-$(brew --prefix opus)/COPYING}"
fi
if [[ ! -f "$opus_license" ]]; then
    echo "Provide HAISHINKIT_OPUS_LICENSE for a custom HAISHINKIT_OPUS_DYLIB." >&2
    exit 1
fi
if [[ ! -f "$opus" ]]; then
    echo "Install libopus (brew install opus), or set HAISHINKIT_OPUS_DYLIB." >&2
    exit 1
fi

"$dotnet_cli" build Desktop.csproj -c Release -f net10.0 -p:TargetFrameworks=net10.0
out="$PWD/bin/Release/net10.0"
bash ../Codecs/VideoToolbox/native/build.sh "$out/libhkvt.dylib"
bash ../Codecs/Aac/native/build.sh "$out/libhkaac.dylib"
bash ../Codecs/Opus/native/build.sh "$out/libhkopus.dylib" "$opus"
cp -fL "$opus" "$out/libopus.dylib"
bash ../Codecs/Vpx/native/build-macos.sh "$out/libhkvpx.dylib"
bash ../Codecs/Portable/native/build-macos.sh "$out/libhkvideo.dylib"
mkdir -p "$out/licenses"
cp -f "$(pkg-config --variable=prefix vpx)/LICENSE" "$out/licenses/libvpx.LICENSE.txt"
cp -f "$(pkg-config --variable=prefix aom)/LICENSE" "$out/licenses/libaom.LICENSE.txt"
cp -f "$opus_license" "$out/licenses/libopus.LICENSE.txt"
bash ../Mixer/Recording/macOS/build.sh "$out/libhkmp4.dylib"
bash ../Mixer/Devices/MacOS/audio/build.sh "$out/libhkmacaudio.dylib"
bash ../Mixer/Devices/MacOS/capture/build.sh "$out/libhkmaccapture.dylib"
xcrun swiftc -O -emit-library ../Mixer/Devices/Desktop/macOS/{Capture,ScreenSize}.swift -o "$out/libhkscreenmac.dylib"
bash ../scripts/build-macos-network.sh "$out"
if [[ "${1:-}" == --build-only ]]; then exit 0; fi
app="$(bash build-macos-app.sh --from-built)"
exec "$app/Contents/MacOS/HaishinKit.Desktop" "$@"
