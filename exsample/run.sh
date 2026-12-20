#!/usr/bin/env bash
set -eu
cd "$(dirname "$0")"
sdk=..
mkdir -p build
out="$PWD/build"
cmake -S "$sdk/Codecs/OpenH264/native" -B "$out/codecs/openh264" -DCMAKE_BUILD_TYPE=Release
cmake --build "$out/codecs/openh264"
cmake -S "$sdk/Mixer/Devices/V4L2/native" -B "$out/mixer-devices/v4l2" -DCMAKE_BUILD_TYPE=Release
cmake --build "$out/mixer-devices/v4l2"
if pkg-config --exists 'libpipewire-0.3 >= 0.3.64'; then
    cmake -S "$sdk/Mixer/Devices/PipeWire/native" -B "$out/mixer-devices/audio" -DCMAKE_BUILD_TYPE=Release
    cmake --build "$out/mixer-devices/audio" --parallel
    export LD_LIBRARY_PATH="$out/mixer-devices/audio${LD_LIBRARY_PATH:+:$LD_LIBRARY_PATH}"
fi
nvdec="${NVDEC_INCLUDE_DIR:-}"
nvenc="${NVENC_INCLUDE_DIR:-}"
if [[ -z "$nvdec" ]] && pkg-config --exists 'ffnvcodec >= 12.1'; then
    nvdec="$(pkg-config --variable=includedir ffnvcodec)/ffnvcodec"
fi
# One module serves both directions. A decode-only header set is still valid.
if [[ -z "$nvenc" && -n "$nvdec" && -f "$nvdec/nvEncodeAPI.h" ]]; then
    nvenc="$nvdec"
fi
if [[ -n "$nvdec" || -n "$nvenc" ]]; then
    cmake -S "$sdk/Codecs/Linux/native" -B "$out/codecs/hardware" -DCMAKE_BUILD_TYPE=Release \
        -DNVDEC_INCLUDE_DIR:PATH="$nvdec" -DNVENC_INCLUDE_DIR:PATH="$nvenc"
    cmake --build "$out/codecs/hardware" --parallel
    export LD_LIBRARY_PATH="$out/codecs/hardware${LD_LIBRARY_PATH:+:$LD_LIBRARY_PATH}"
fi
if pkg-config --exists vpx; then
    cmake -S "$sdk/Codecs/Vpx/native" -B "$out/codecs/vpx" -DCMAKE_BUILD_TYPE=Release
    cmake --build "$out/codecs/vpx" --parallel
    export LD_LIBRARY_PATH="$out/codecs/vpx${LD_LIBRARY_PATH:+:$LD_LIBRARY_PATH}"
fi
for codec in aom libde265; do
    if ! pkg-config --exists "$codec"; then continue; fi
    if [[ "$codec" == aom ]]; then option=HKVIDEO_AV1_ONLY; else option=HKVIDEO_HEVC_ONLY; fi
    cmake -S "$sdk/Codecs/Portable/native" -B "$out/codecs/$codec" -DCMAKE_BUILD_TYPE=Release "-D$option=ON"
    cmake --build "$out/codecs/$codec" --parallel
    export LD_LIBRARY_PATH="$out/codecs/$codec${LD_LIBRARY_PATH:+:$LD_LIBRARY_PATH}"
done
if pkg-config --exists 'libportal >= 0.7' libpipewire-0.3 xcb; then
    cmake -S "$sdk/Mixer/Devices/Desktop/native" -B "$out/mixer-devices/screen" -DCMAKE_BUILD_TYPE=Release
    cmake --build "$out/mixer-devices/screen" --parallel
    export LD_LIBRARY_PATH="$out/mixer-devices/screen${LD_LIBRARY_PATH:+:$LD_LIBRARY_PATH}"
fi
dotnet build ./Desktop.csproj -c Release --artifacts-path "$out/dotnet"
exec dotnet "$out/dotnet/bin/Desktop/release/HaishinKit.Desktop.dll" "$@"
