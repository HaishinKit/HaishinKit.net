#!/usr/bin/env bash
# Use a process-local stub to reproduce a loadable library missing Vulkan entry points.
set -euo pipefail
cd "$(dirname "$0")"
tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT
echo 'int placeholder(void) { return 0; }' > "$tmp/empty.c"
case "$(uname -s)" in
    Darwin) cc -dynamiclib "$tmp/empty.c" -o "$tmp/libvulkan.dylib" ;;
    Linux) cc -shared -fPIC "$tmp/empty.c" -o "$tmp/libvulkan.so.1"
           ln -s libvulkan.so.1 "$tmp/libvulkan.so" ;;
    *) echo 'Requires macOS or Linux.' >&2; exit 1 ;;
esac
dotnet build -c Release -p:HaishinKitEnableVulkan=true -p:NuGetAudit=false --artifacts-path "$tmp/build"
DYLD_LIBRARY_PATH="$tmp" LD_LIBRARY_PATH="$tmp" dotnet "$tmp/build/bin/VideoCompositorValidation/release/VideoCompositorValidation.dll" --expect-missing-symbol
