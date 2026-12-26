#!/usr/bin/env bash
# Shared build for the complete managed release and the three development feeds.
set -euo pipefail
root=$(cd "$(dirname "$0")/.." && pwd)
group=$1
case "$group" in
    all|codecs|streaming|screen-objects) ;;
    *) echo "Unknown package group: $group" >&2; exit 2 ;;
esac
mkdir -p -- "$2"
feed=$(cd -- "$2" && pwd)
build=$(mktemp -d "${TMPDIR:-/tmp}/hk-pack.XXXXXXXX")
trap 'rm -rf -- "$build"' EXIT
options=(-c Release -m:1 --artifacts-path "$build" -p:HaishinKitEnableVulkan=true)
if [[ -n "${3:-}" ]]; then options+=("-p:Version=$3"); fi

# Resolve opt-in private assets relative to the caller, never the project.
codec_assets=
streaming_assets=
if [[ $group == codecs && -n "${HK_CODEC_ASSETS:-}" ]]; then
    codec_assets=$(cd -- "$HK_CODEC_ASSETS" && pwd)
fi
if [[ $group == streaming && -n "${HK_STREAMING_ASSETS:-}" ]]; then
    streaming_assets=$(cd -- "$HK_STREAMING_ASSETS" && pwd)
fi
if command -v cygpath >/dev/null; then
    if [[ -n "$codec_assets" ]]; then codec_assets=$(cygpath -aw "$codec_assets"); fi
    if [[ -n "$streaming_assets" ]]; then streaming_assets=$(cygpath -aw "$streaming_assets"); fi
fi
options+=("-p:HaishinKitCodecAssets=$codec_assets" "-p:HaishinKitStreamingAssets=$streaming_assets")
cd "$root"
projects=(HaishinKit.csharp.csproj)
if [[ $group == all || $group == codecs ]]; then
    dotnet build Codecs/All/HaishinKit.Codecs.csproj "${options[@]}"
    projects+=(Codecs/*/HaishinKit.Codecs*.csproj)
fi
if [[ $group == all || $group == streaming ]]; then
    dotnet build Streaming/All/HaishinKit.Streaming.csproj "${options[@]}"
    projects+=(Streaming/*/HaishinKit.Streaming*.csproj)
fi
if [[ $group == all || $group == screen-objects ]]; then
    dotnet build Mixer/Screens/All/HaishinKit.ScreenObjects.All.csproj "${options[@]}"
    projects+=(Mixer/Screens/*/HaishinKit.ScreenObjects.*.csproj)
fi
for project in "${projects[@]}"; do
    dotnet pack "$project" "${options[@]}" --no-build -o "$feed"
done
