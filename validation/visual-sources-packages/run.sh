#!/usr/bin/env bash
set -euo pipefail
feed=$(cd "${1:?Supply the local feed directory}" && pwd)
resources=
if [[ -n "${3:-}" ]]; then resources=$(cd "$3" && pwd); fi
cd "$(dirname "$0")"
project=VisualSourcesPackagesValidation.csproj
host=$(dotnet msbuild "$project" -nologo -getProperty:NETCoreSdkRuntimeIdentifier)
host=${host%$'\r'}
stage=$(mktemp -d "${TMPDIR:-/tmp}/hk-visual.XXXXXXXX")
trap 'rm -rf -- "$stage"' EXIT
source ../nuget/consumer.sh
options=(-c Release -m:1 --self-contained false -p:UseAppHost=false -p:NuGetAudit=false)
if [[ -n "${2:-}" ]]; then options+=("-p:ScreenObjectsVersion=$2"); fi

publish_visual() {
    local rid=$1 selection=$2 out=$3 framework=net10.0
    if [[ $rid == win-* ]]; then framework=net10.0-windows; fi
    dotnet publish "$project" "${options[@]}" "${sources[@]}" -r "$rid" -f "$framework" -p:Selection="$selection" \
        --artifacts-path "$out/build" -o "$out/app"
}

require_assets() {
    local app=$1 file
    shift
    for file in "$@"; do
        [[ -s "$app/$file" ]] || { echo "Missing asset: $app/$file" >&2; exit 1; }
    done
}

# Check both dependency groups, executing managed and native checks on the host.
other=win-x64
if [[ $host == win-* ]]; then other=linux-x64; fi
for rid in "$host" "$other"; do
    for selection in Core Pag Lottie Both; do
        out="$stage/$rid-$selection"
        publish_visual "$rid" "$selection" "$out"
        app="$out/app"
        assets=(HaishinKit.csharp.dll)
        forbidden=(HaishinKit.ScreenObjects.All.dll HaishinKit.VisualSources.dll .playwright '*[Pp]laywright*' '*WebView2*' 'lottie-web*')
        if [[ $selection == Pag || $selection == Both ]]; then
            assets+=(HaishinKit.ScreenObjects.Pag.dll)
        else
            forbidden+=(HaishinKit.ScreenObjects.Pag.dll 'libpag.*' pag.dll)
        fi
        if [[ $selection == Lottie || $selection == Both ]]; then
            assets+=(HaishinKit.ScreenObjects.Lottie.dll SkiaSharp.Skottie.dll)
            case "$rid" in
                win-*) assets+=(libSkiaSharp.dll) ;;
                osx-*) assets+=(libSkiaSharp.dylib) ;;
                linux-*) assets+=(libSkiaSharp.so) ;;
            esac
        else
            forbidden+=(HaishinKit.ScreenObjects.Lottie.dll '*SkiaSharp*')
        fi
        require_assets "$app" "${assets[@]}"
        for pattern in "${forbidden[@]}"; do
            if compgen -G "$app/$pattern" >/dev/null; then
                echo "Unexpected $rid $selection asset: $pattern" >&2; exit 1
            fi
        done
        if [[ $rid == "$host" ]]; then
            dotnet "$app/VisualSourcesPackagesValidation.dll" ${resources:+"$resources"}
        fi
        echo "PASS: $rid $selection package isolation"
    done
done

# Publish the complete extension once per OS, using the actual architecture on the host.
for rid in win-x64 linux-x64 osx-arm64; do
    if [[ ${host%%-*} == "${rid%%-*}" ]]; then rid=$host; fi
    publish_visual "$rid" All "$stage/$rid"
    app="$stage/$rid/app"
    assets=(HaishinKit.csharp.dll HaishinKit.ScreenObjects.All.dll HaishinKit.ScreenObjects.Pag.dll
            HaishinKit.ScreenObjects.Lottie.dll SkiaSharp.Skottie.dll lottie-web.LICENSE)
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
    require_assets "$app" "${assets[@]}"
    [[ ! -f "$app/HaishinKit.VisualSources.dll" ]]
    cmp ../../Mixer/Screens/Lottie/Assets/lottie-web.LICENSE "$app/lottie-web.LICENSE"
    echo "PASS: $rid visual package files"
done
dotnet "$stage/$host/app/VisualSourcesPackagesValidation.dll" ${resources:+"$resources"}
