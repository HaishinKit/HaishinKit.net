#!/usr/bin/env bash
# Build, validate and stage an unpublished set of modular NuGet packages.
set -euo pipefail
root=$(cd "$(dirname "$0")/.." && pwd)
if (( $# > 2 )); then
    echo "Usage: bash scripts/pack.sh [new-feed-directory [version]]" >&2
    exit 2
fi
for name in HK_CODEC_ASSETS HK_STREAMING_ASSETS HaishinKitCodecAssets HaishinKitStreamingAssets \
            HaishinKitProviderAssets HaishinKitLocalNativeDirectory LinuxNativeRoot HaishinKitCoreAssembly; do
    if [[ -n "${!name:-}" ]]; then
        echo "Unset $name before packing a managed release." >&2
        exit 2
    fi
done
version=${2:-$(dotnet msbuild "$root/HaishinKit.csharp.csproj" -nologo -getProperty:HaishinKitPackageVersion)}
version=${version%$'\r'}
if [[ ! $version =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[A-Za-z0-9-]+(\.[A-Za-z0-9-]+)*)?$ ]]; then
    echo "Expected a three-part version with an optional prerelease suffix." >&2
    exit 2
fi
output=${1:-"$root/obj/nuget/releases/$version"}
if [[ -e "$output" || -L "$output" ]]; then
    echo "Choose a new output directory. Already exists: $output" >&2
    exit 2
fi
mkdir -p -- "$(dirname "$output")"
stage=$(mktemp -d "$(dirname "$output")/.hk-release.XXXXXXXX")
trap 'rm -rf -- "$stage"' EXIT
feed="$stage/feed"
bash "$root/scripts/pack-modules.sh" all "$feed" "$version"
python3 "$root/validation/nuget/check.py" "$feed" "$version" --release
for suite in codec streaming visual-sources; do
    bash "$root/validation/$suite-packages/run.sh" "$feed" "$version"
done
# A concurrent pack may have finished while the tests ran. Never move into its feed.
python3 - "$feed" "$output" <<'PYTHON'
import os
import sys

source, output = sys.argv[1:]
if os.path.lexists(output):
    sys.exit(f"Output already exists: {output}")
os.rename(source, output)
PYTHON
echo "Verified local packages: $output"
