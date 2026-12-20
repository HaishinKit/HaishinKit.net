#!/usr/bin/env bash
set -euo pipefail
feed=$(cd "${1:?Supply the local feed directory}" && pwd)
cd "$(dirname "$0")"
project=VisualSourcesPackagesValidation.csproj
host=$(dotnet msbuild "$project" -nologo -getProperty:NETCoreSdkRuntimeIdentifier)
host=${host%$'\r'}
stage=$(mktemp -d "${TMPDIR:-/tmp}/hk-visual.XXXXXXXX")
trap 'rm -rf -- "$stage"' EXIT
source ../nuget/consumer.sh
options=(-c Release -m:1 --self-contained false -p:UseAppHost=false -p:NuGetAudit=false)
if [[ -n "${2:-}" ]]; then options+=("-p:VisualSourcesVersion=$2"); fi

# Publish once per OS, using the actual architecture on the host.
for rid in win-x64 linux-x64 osx-arm64; do
    if [[ ${host%%-*} == "${rid%%-*}" ]]; then rid=$host; fi
    framework=net10.0
    if [[ $rid == win-* ]]; then framework=net10.0-windows; fi
    out="$stage/$rid"
    app="$out/app"
    dotnet publish "$project" "${options[@]}" "${sources[@]}" -r "$rid" -f "$framework" \
        --artifacts-path "$out/build" -o "$app"
    assets=(HaishinKit.csharp.dll HaishinKit.VisualSources.dll SkiaSharp.Skottie.dll lottie-web.LICENSE)
    if [[ $rid == win-* ]]; then
        assets+=(Microsoft.Web.WebView2.Core.dll WebView2Loader.dll libSkiaSharp.dll)
        assets+=(Microsoft.Web.WebView2.LICENSE Microsoft.Web.WebView2.ThirdPartyNotices.txt)
        [[ ! -f "$app/Microsoft.Playwright.dll" ]]
    else
        assets+=(Microsoft.Playwright.dll .playwright/package/cli.js .playwright/node/LICENSE)
        assets+=(.playwright/package/LICENSE .playwright/package/NOTICE .playwright/package/ThirdPartyNotices.txt)
        if [[ $rid == osx-* ]]; then
            assets+=(libSkiaSharp.dylib ".playwright/node/darwin-${rid#osx-}/node")
        else
            assets+=(libSkiaSharp.so ".playwright/node/$rid/node")
        fi
        [[ ! -f "$app/Microsoft.Web.WebView2.Core.dll" ]]
    fi
    for file in "${assets[@]}"; do
        [[ -s "$app/$file" ]] || { echo "Missing $rid asset: $file" >&2; exit 1; }
    done
    cmp ../../Mixer/Screens/Lottie/Assets/lottie-web.LICENSE "$app/lottie-web.LICENSE"
    echo "PASS: $rid visual package files"
done
dotnet "$stage/$host/app/VisualSourcesPackagesValidation.dll"
