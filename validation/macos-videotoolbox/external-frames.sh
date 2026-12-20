#!/usr/bin/env bash
set -euo pipefail
root="$(cd "$(dirname "$0")/../.." && pwd)"
out="${1:-/tmp/haishinkit-vt-external}"
mkdir -p "$out"
for codec in h264 h265; do
    prefix="$out/$codec"
    if [[ "$codec" == h264 ]]; then
        ffmpeg -v error -y -f lavfi -i 'testsrc2=size=160x96:rate=30' -frames:v 24 \
            -c:v libx264 -pix_fmt yuv420p -g 12 -bf 2 -threads 1 "$prefix.mp4"
        filter=h264_mp4toannexb
        muxer=h264
    else
        ffmpeg -v error -y -f lavfi -i 'testsrc2=size=160x96:rate=30' -frames:v 24 \
            -c:v libx265 -pix_fmt yuv420p -g 12 -bf 2 -threads 1 \
            -x265-params 'pools=none:frame-threads=1:log-level=error' "$prefix.mp4"
        filter=hevc_mp4toannexb
        muxer=hevc
    fi
    ffmpeg -v error -y -i "$prefix.mp4" -c:v copy -an -bsf:v "$filter" -f "$muxer" "$prefix.$codec"
    ffprobe -v error -select_streams v:0 -show_packets -show_streams \
        -show_entries packet=pts,dts:stream=time_base -of json "$prefix.mp4" > "$prefix.timing.json"
    ffprobe -v error -show_packets -show_entries packet=pos,size -of json "$prefix.$codec" > "$prefix.offsets.json"
    dotnet "$root/validation/macos-videotoolbox/bin/Release/net10.0/MacOSVideoToolboxValidation.dll" --external "$prefix" "$codec"
done

# A 16-frame fallback at 5 fps exceeds the live receiver's audio queue. VUI says zero reorder.
for profile in main high; do
    prefix="$out/h264-$profile-5fps"
    ffmpeg -v error -y -f lavfi -i 'testsrc2=size=160x96:rate=5' -frames:v 24 \
        -c:v libx264 -profile:v "$profile" -pix_fmt yuv420p -g 12 -bf 0 -threads 1 \
        -x264-params aud=1 "$prefix.mp4"
    ffmpeg -v error -y -i "$prefix.mp4" -c:v copy -an -bsf:v h264_mp4toannexb -f h264 "$prefix.h264"
    ffprobe -v error -select_streams v:0 -show_packets -show_streams \
        -show_entries packet=pts,dts:stream=time_base -of json "$prefix.mp4" > "$prefix.timing.json"
    ffprobe -v error -show_packets -show_entries packet=pos,size -of json "$prefix.h264" > "$prefix.offsets.json"
    dotnet "$root/validation/macos-videotoolbox/bin/Release/net10.0/MacOSVideoToolboxValidation.dll" --external "$prefix" h264 --low-delay
done
