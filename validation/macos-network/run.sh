#!/usr/bin/env bash
set -euo pipefail
root="$(cd "$(dirname "$0")/../.." && pwd)"
fixture="${1:?Pass a 32+ second H.264 Baseline/no-B + AAC-LC 48k stereo 440/880Hz fixture}"
out="${2:-/tmp/haishinkit-macos-network-$(date +%Y%m%d-%H%M%S)}"
ffmpeg="${FFMPEG:-ffmpeg}"
protocols="$("$ffmpeg" -hide_banner -protocols 2>/dev/null)"
formats="$("$ffmpeg" -hide_banner -formats 2>/dev/null)"
[[ "$protocols" == *$'\n  srt\n'* && "$formats" == *' whip '* ]] || { echo 'FFmpeg must support SRT and WHIP. Set FFMPEG to the ffmpeg-full binary.' >&2; exit 1; }
harness="$root/validation/macos-network/bin/Release/net10.0/MacOSNetworkValidation.dll"
[[ -f "$harness" ]] || { echo 'Build validation/macos-network and place its native libraries first.' >&2; exit 1; }
mkdir -p "$out"
publisher=
cleanup() { if [[ -n "$publisher" ]]; then kill "$publisher" 2>/dev/null || true; wait "$publisher" 2>/dev/null || true; publisher=; fi; }
trap cleanup EXIT
srt_port="${SRT_PORT:-21973}"
rtc_port="${RTC_PORT:-21971}"
for protocol in srt whip; do
    case_out="$out/$protocol-send"
    mkdir -p "$case_out"
    path="validation-$protocol-$$"
    if [[ "$protocol" == srt ]]; then destination="srt://127.0.0.1:$srt_port?streamid=publish:$path"; else destination="http://127.0.0.1:$rtc_port/$path/whip"; fi
    dotnet "$harness" publish "$destination" 34 "$case_out" > "$case_out/sdk.log" 2>&1 &
    publisher=$!
    sleep 4
    "$ffmpeg" -hide_banner -y -i "srt://127.0.0.1:$srt_port?streamid=read:$path&timeout=10000000" \
        -ss 2 -t 21 -map 0:v:0 -an -f framemd5 "$case_out/video.framemd5" \
        -ss 2 -t 21 -map 0:a:0 -vn -ac 2 -ar 48000 -c:a pcm_s16le -f s16le "$case_out/decoded.s16le" > "$case_out/ffmpeg.log" 2>&1
    wait "$publisher"
    publisher=
    ruby "$root/validation/macos-network/verify.rb" "$case_out/video.framemd5" "$case_out/decoded.s16le" > "$case_out/observation.json"
done
for protocol in srt whep; do
    case_out="$out/$protocol-receive"
    mkdir -p "$case_out"
    path="validation-$protocol-$$"
    if [[ "$protocol" == srt ]]; then
        "$ffmpeg" -hide_banner -loglevel warning -re -i "$fixture" -t 32 -c copy -f mpegts "srt://127.0.0.1:$srt_port?streamid=publish:$path" > "$case_out/ffmpeg.log" 2>&1 &
        destination="srt://127.0.0.1:$srt_port?streamid=read:$path"
    else
        "$ffmpeg" -hide_banner -loglevel warning -re -i "$fixture" -t 32 -c:v copy -c:a libopus -ar 48000 -ac 2 -b:a 128k -strict experimental -f whip "http://127.0.0.1:$rtc_port/$path/whip" > "$case_out/ffmpeg.log" 2>&1 &
        destination="http://127.0.0.1:$rtc_port/$path/whep"
    fi
    publisher=$!
    sleep 4
    dotnet "$harness" "receive-$protocol" "$destination" 20 "$case_out" > "$case_out/sdk.log" 2>&1
    cleanup
    ruby "$root/validation/macos-network/verify.rb" --pcm "$case_out/decoded.s16le" > "$case_out/pcm-observation.json"
done
printf 'PASS: four localhost cases; evidence: %s\n' "$out"
