#!/usr/bin/env bash
set -euo pipefail
root="$(cd "$(dirname "$0")/../.." && pwd)"
cd "$root"
out="$root/validation/macos-mp4/bin/Release/net10.0"
result="$(mktemp -d "${TMPDIR:-/tmp}/HaishinKit-mp4.XXXXXX")"
dotnet build validation/macos-mp4 -c Release -p:TargetFrameworks=net10.0
bash Mixer/Recording/macOS/build.sh "$out/libhkmp4.dylib"
# Compile the invariant test with the implementation in one file; no test exports in the dylib.
cat Mixer/Recording/macOS/Recording.swift validation/macos-mp4/NativeValidation.swift > "$result/NativeValidation.swift"
xcrun swiftc -parse-as-library -O "$result/NativeValidation.swift" -o "$result/native-validation"
"$result/native-validation"
dotnet "$out/MacOSMp4Validation.dll" "$result"
ffmpeg="${FFMPEG:-ffmpeg}"
"$ffmpeg" -v error -i "$result/audio-video.mp4" -map 0:v -f framemd5 "$result/video.md5" -map 0:a -f s16le "$result/audio.s16le"
"$ffmpeg" -v error -i "$result/video-only.mp4" -f null -
ruby validation/macos-mp4/verify.rb "$result"
printf 'Validation artifacts: %s\n' "$result"
