#!/usr/bin/env bash
set -euo pipefail
feed=$(cd "${1:?Supply the local feed directory}" && pwd)
cd "$(dirname "$0")"
stage=$(mktemp -d "${TMPDIR:-/tmp}/hk-streaming.XXXXXXXX")
trap 'rm -rf -- "$stage"' EXIT
source ../nuget/consumer.sh
if [[ -n "${2:-}" ]]; then sources+=("-p:StreamingVersion=$2"); fi
for provider in Base Rtmp Srt WebRtc All; do
    out="$stage/$provider"
    dotnet publish StreamingPackagesValidation.csproj -c Release -m:1 "${sources[@]}" --artifacts-path "$out/build" \
        -o "$out/app" -p:Provider="$provider" -p:NuGetAudit=false -p:UseAppHost=false
    dotnet "$out/app/StreamingPackagesValidation.dll" "$provider" "${@:3}"
done
