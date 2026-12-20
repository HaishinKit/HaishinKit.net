#!/usr/bin/env bash
set -euo pipefail
root="$(cd "$(dirname "$0")/../.." && pwd)"
out="${1:-/tmp/haishinkit-aac-decode-fixtures}"
mkdir -p "$out"
for rate in 8000 11025 12000 16000 22050 24000 32000 44100 48000 64000 88200 96000; do
    for channels in 1 2; do
        source="aevalsrc=0.25*sin(2*PI*440*t):s=$rate:d=1"
        if [[ "$channels" == 2 ]]; then source="aevalsrc=0.25*sin(2*PI*440*t)|0.25*sin(2*PI*880*t):s=$rate:d=1"; fi
        file="$out/$rate-$channels.aac"
        ffmpeg -v error -y -f lavfi -i "$source" -c:a aac -profile:a aac_low -b:a 64000 -f adts "$file"
        dotnet "$root/validation/macos-aac-decoder/bin/Release/net10.0/MacOSAacDecoderValidation.dll" --fixture "$file"
    done
done
