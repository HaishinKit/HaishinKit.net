#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"
out="$PWD/bin/Release/net10.0"
app="$PWD/build/macos/HaishinKit.app"
if [[ "${1:-}" != --from-built ]]; then
    bash run-macos.sh --build-only
fi
mkdir -p "$(dirname "$app")"
temporary="$(mktemp -d "$(dirname "$app")/.HaishinKit-stage.XXXXXX")"
trap 'rm -rf "$temporary"' EXIT
staged="$temporary/HaishinKit.app"
mkdir -p "$staged/Contents/MacOS" "$staged/Contents/Resources"
# Keep the framework-dependent app host alongside its assemblies and native bridges.
cp -Rf "$out/." "$staged/Contents/MacOS/"
cat > "$staged/Contents/Info.plist" <<'PLIST'
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
<key>CFBundleIdentifier</key><string>com.haishinkit.csharp.example</string>
<key>CFBundleName</key><string>HaishinKit CSharp</string>
<key>CFBundleDisplayName</key><string>HaishinKit CSharp</string>
<key>CFBundleExecutable</key><string>HaishinKit.Desktop</string>
<key>CFBundlePackageType</key><string>APPL</string>
<key>CFBundleVersion</key><string>1</string>
<key>CFBundleShortVersionString</key><string>0.1</string>
<key>LSMinimumSystemVersion</key><string>27.2</string>
<key>NSHighResolutionCapable</key><true/>
<key>NSCameraUsageDescription</key><string>選択したカメラの映像をプレビュー・配信に使用します。</string>
<key>NSMicrophoneUsageDescription</key><string>選択したマイクの音声をモニター・配信に使用します。</string>
</dict></plist>
PLIST
ruby ../scripts/check-macos-deployment.rb "$staged/Contents/MacOS"
codesign --force --deep --sign "${HAISHINKIT_CODESIGN_IDENTITY:--}" "$staged"
# Do not overwrite a running bundle in place; replace only after the staged build is signed.
if [[ -e "$app" ]]; then mv "$app" "$temporary/previous.app"; fi
if ! mv "$staged" "$app"; then
    if [[ -e "$temporary/previous.app" ]] && ! mv "$temporary/previous.app" "$app"; then
        trap - EXIT
        echo "Restore the previous generated app from $temporary/previous.app" >&2
    fi
    exit 1
fi
printf '%s\n' "$app"
