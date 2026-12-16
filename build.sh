#!/bin/bash
set -euo pipefail

cd "$(dirname "$0")"
core/build-apple.sh
node scripts/architecture-check.mjs
build_args=(--configuration release --arch arm64 --arch x86_64)
swift build "${build_args[@]}"
bin_path=$(swift build "${build_args[@]}" --show-bin-path)
app="$PWD/dist/OpenSkydive.app"

mkdir -p "$app/Contents/MacOS" "$app/Contents/Frameworks" "$app/Contents/Resources"
install -m 644 Brand/SkydiveAppIcon.icns "$app/Contents/Resources/"
install -m 755 "$bin_path/OpenSkydive" "$app/Contents/MacOS/OpenSkydive"
fixture="$app/Contents/Helpers/CaptureBackdrop.app"
mkdir -p "$fixture/Contents/MacOS"
install -m 755 "$bin_path/CaptureBackdrop" "$fixture/Contents/MacOS/CaptureBackdrop"
cat > "$fixture/Contents/Info.plist" <<'PLIST'
<?xml version="1.0" encoding="UTF-8"?>
<plist version="1.0"><dict>
    <key>CFBundleExecutable</key><string>CaptureBackdrop</string>
    <key>CFBundleIdentifier</key><string>local.openskydive.captureprobe</string>
    <key>CFBundlePackageType</key><string>APPL</string>
    <key>LSUIElement</key><true/>
</dict></plist>
PLIST
codesign --force --sign - "$fixture"
for architecture in arm64 x86_64; do
    lipo "$app/Contents/MacOS/OpenSkydive" -verify_arch "$architecture"
    lipo "$fixture/Contents/MacOS/CaptureBackdrop" -verify_arch "$architecture"
done
framework="$PWD/.build/artifacts/webrtc-xcframework/LiveKitWebRTC/LiveKitWebRTC.xcframework/macos-arm64_x86_64/LiveKitWebRTC.framework"
ditto "$framework" "$app/Contents/Frameworks/LiveKitWebRTC.framework"
cat > "$app/Contents/Info.plist" <<'PLIST'
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
    <key>CFBundleExecutable</key><string>OpenSkydive</string>
    <key>CFBundleIdentifier</key><string>local.openskydive.desktop</string>
    <key>CFBundleName</key><string>OpenSkydive</string>
    <key>CFBundleIconFile</key><string>SkydiveAppIcon.icns</string>
    <key>CFBundlePackageType</key><string>APPL</string>
    <key>CFBundleShortVersionString</key><string>0.2.0</string>
    <key>CFBundleVersion</key><string>2</string>
    <key>LSMinimumSystemVersion</key><string>14.0</string>
    <key>NSHighResolutionCapable</key><true/>
    <key>NSMicrophoneUsageDescription</key><string>Share your voice with Skydive when you turn on the microphone.</string>
</dict>
</plist>
PLIST
codesign --force --sign - "$app/Contents/Frameworks/LiveKitWebRTC.framework"
codesign --force --sign - "$app"
printf '%s\n' "$app"
