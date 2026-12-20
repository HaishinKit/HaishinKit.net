#!/usr/bin/env bash
set -euo pipefail

root=$(cd "$(dirname "$0")/.." && pwd)
feed=${1:-"$root/obj/p1-pack/feed"}
version=${2:-0.1.0-local.1}
if (( $# > 2 )) || [[ ! "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[a-zA-Z0-9.-]+)?$ ]]; then
    echo "Usage: bash scripts/pack-local-linux.sh [feed-directory [version]]" >&2
    exit 2
fi
if [[ "$(uname -s)" != Linux || "$(uname -m)" != x86_64 ]] || ! getconf GNU_LIBC_VERSION >/dev/null 2>&1; then
    echo "Pack on a Linux x64 glibc host." >&2
    exit 1
fi
mkdir -p -- "$feed"
feed=$(cd "$feed" && pwd)
cd "$root"
stage=$(mktemp -d "${TMPDIR:-/tmp}/haishinkit-linux.XXXXXXXX")
trap 'rm -rf -- "$stage"' EXIT
mkdir "$stage/feed"
export NUGET_PACKAGES="$stage/packages"

cmake -S Codecs/OpenH264/native -B "$stage/openh264" -DCMAKE_BUILD_TYPE=Release
cmake --build "$stage/openh264" --parallel
cmake -S Mixer/Devices/V4L2/native -B "$stage/v4l2" -DCMAKE_BUILD_TYPE=Release
cmake --build "$stage/v4l2" --parallel

# Optional native modules are built independently so a headless SDK needs no desktop or GPU headers.
extras=()
for module in hkscreen hkvideo hkvideo_av1 hkvideo_hevc hkvideo_hw hkaudio; do
    if [[ -n "${HK_LINUX_EXTRA_NATIVE:-}" && -f "$HK_LINUX_EXTRA_NATIVE/lib$module.so" ]]; then
        mkdir -p "$stage/extra"
        cp -- "$HK_LINUX_EXTRA_NATIVE/lib$module.so" "$stage/extra/"
        extras+=("lib$module.so")
    fi
done

# Keep the codecs and their SDK reference on the same portable TFM. No Windows dependencies are restored.
dotnet build Codecs/All/HaishinKit.Codecs.csproj -c Release -f net10.0 \
    --artifacts-path "$stage/sdk" -o "$stage/codecs" -p:TargetFrameworks=net10.0 -p:RestoreSources="$stage/feed"
dotnet build Streaming/All/HaishinKit.Streaming.csproj -c Release -f net10.0 \
    --artifacts-path "$stage/sdk" -o "$stage/codecs" -p:TargetFrameworks=net10.0 -p:RestoreSources="$stage/feed"
dotnet pack HaishinKit.csharp.csproj -c Release --artifacts-path "$stage/sdk" -o "$stage/feed" \
    -p:TargetFrameworks=net10.0 -p:PackageVersion="$version" -p:LinuxNativeRoot="$stage" \
    -p:HaishinKitLocalCodecDirectory="$stage/codecs" -p:DirectoryBuildTargetsPath="$root/scripts/Pack-LocalLinux.targets" -p:RestoreSources="$stage/feed"

# A clean, local-only consumer ensures both the managed assembly and RID-specific assets resolve.
dotnet build validation/linux-package/LinuxPackageValidation.csproj -c Release \
    --source "$stage/feed" --artifacts-path "$stage/consumer" -o "$stage/app" \
    -p:LinuxPackageVersion="$version" -p:RuntimeIdentifier=linux-x64 -p:UseAppHost=false
packages=("$stage/feed/"*.nupkg)
[[ ${#packages[@]} == 1 && -f "${packages[0]}" ]]
dotnet "$stage/app/LinuxPackageValidation.dll" "${packages[0]}" "${extras[@]}"
cp -- "${packages[0]}" "$feed/"
echo "Local package: $feed/$(basename "${packages[0]}")"
