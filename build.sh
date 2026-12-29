#!/bin/bash
set -euo pipefail

cd "$(dirname "$0")"
if [[ -n ${WINDIVE_MAC_OUTPUT:-} ]]; then
    export RUSTFLAGS="${RUSTFLAGS:-} --remap-path-prefix=$HOME=/builder"
fi
configuration=release
if [[ ${1:-} == --fast ]]; then
    if [[ -n ${WINDIVE_MAC_OUTPUT:-} ]]; then echo '--fast is for local checks, not for a distribution' >&2; exit 1; fi
    configuration=debug
fi
version=${WINDIVE_VERSION:-0.2.0}
build=${WINDIVE_BUILD:-2}
public_key=$(cat updates/macos-public.txt)
[[ $version =~ ^[0-9]+\.[0-9]+\.[0-9]+$ && $build =~ ^[1-9][0-9]*$ ]] || { echo 'Expected WINDIVE_VERSION=x.y.z and a positive WINDIVE_BUILD' >&2; exit 1; }
[[ $public_key =~ ^[A-Za-z0-9+/]{43}=$ ]] || { echo 'Invalid Sparkle public key in updates/macos-public.txt' >&2; exit 1; }
sign=(codesign --force --sign "${WINDIVE_MAC_IDENTITY:--}")
if [[ -n ${WINDIVE_MAC_IDENTITY:-} ]]; then sign+=(--options runtime --timestamp); fi
if [[ -d .build/artifacts/sparkle/Sparkle/Sparkle.xcframework ]]; then
    core/build-apple.sh
else
    swift package --disable-automatic-resolution resolve &
    dependencies=$!
    core/build-apple.sh || { wait "$dependencies" || true; exit 1; }
    wait "$dependencies"
fi
node tools/architecture-check.mjs
build_args=(--configuration "$configuration" --arch arm64 --arch x86_64 --disable-automatic-resolution)
app="${WINDIVE_MAC_OUTPUT:-$PWD/dist}/OpenSkydive.app"
if [[ ${1:-} == --unified ]]; then
    if [[ -z ${WINDIVE_MAC_OUTPUT:-} ]]; then app="$PWD/dist/unified/macos-universal/Windive RTC.app"; fi
fi
if [[ -n ${WINDIVE_MAC_OUTPUT:-} ]]; then
    build_args+=(-Xswiftc -DWINDIVE_DISTRIBUTION)
fi
rtc="$PWD/.build/tailrtc/target"
helpers=()
for target in aarch64-apple-darwin x86_64-apple-darwin; do
    CARGO_TARGET_DIR="$rtc/$target" CARGO_BUILD_TARGET=$target MACOSX_DEPLOYMENT_TARGET=14.0 \
        RUSTFLAGS="${RUSTFLAGS:-} --remap-path-prefix=$PWD=/windive" node clients/tailrtc/build.mjs &
    helpers+=($!)
done
failed=0
swift build "${build_args[@]}" || failed=1
for helper_build in "${helpers[@]}"; do wait "$helper_build" || failed=1; done
if [[ $failed != 0 ]]; then exit 1; fi
bin_path=$(swift build "${build_args[@]}" --show-bin-path)
rm -rf "$app/Contents/Frameworks" "$app/Contents/Resources"
mkdir -p "$app/Contents/MacOS" "$app/Contents/Frameworks" "$app/Contents/Resources"
install -m 644 Brand/{SkydiveAppIcon.icns,voice-start.wav,voice-end.wav} "$app/Contents/Resources/"
install -m 644 LICENSE "$app/Contents/Resources/Windive-LICENSE.txt"
install -m 644 "$rtc"/aarch64-apple-darwin/aarch64-apple-darwin/release/{TailRemote-AGPL-3.0.txt,TailRemote-ThirdParty.md} NOTICE "$app/Contents/Resources/"
helper="$app/Contents/MacOS/windive-rtc"
lipo -create "$rtc"/{aarch64-apple-darwin/aarch64-apple-darwin,x86_64-apple-darwin/x86_64-apple-darwin}/release/windive-rtc -output "$helper"
"${sign[@]}" "$helper"
install -m 755 "$bin_path/OpenSkydive" "$app/Contents/MacOS/OpenSkydive"
fixture="$app/Contents/Helpers/CaptureBackdrop.app"
mkdir -p "$fixture/Contents/MacOS"
install -m 755 "$bin_path/CaptureBackdrop" "$fixture/Contents/MacOS/CaptureBackdrop"
if [[ -n ${WINDIVE_MAC_OUTPUT:-} ]]; then
    for binary in "$app/Contents/MacOS/OpenSkydive" "$fixture/Contents/MacOS/CaptureBackdrop"; do
        strip -S "$binary"
        if LC_ALL=C grep -aFq "$HOME/" "$binary"; then
            echo 'Local home path remains in release binary.' >&2
            exit 1
        fi
    done
fi
for binary in "$app/Contents/MacOS/OpenSkydive" "$fixture/Contents/MacOS/CaptureBackdrop"; do
    paths=$(otool -arch all -l "$binary" | sed -n 's/^ *path \(.*\.xctoolchain\/usr\/lib\/swift[^ ]*\) (offset .*/\1/p' | sort -u)
    while IFS= read -r path; do
        if [[ -n $path ]]; then install_name_tool -delete_rpath "$path" "$binary"; fi
    done <<< "$paths"
done
cat > "$fixture/Contents/Info.plist" <<'PLIST'
<?xml version="1.0" encoding="UTF-8"?>
<plist version="1.0"><dict>
    <key>CFBundleExecutable</key><string>CaptureBackdrop</string>
    <key>CFBundleIdentifier</key><string>local.openskydive.captureprobe</string>
    <key>CFBundlePackageType</key><string>APPL</string>
    <key>LSUIElement</key><true/>
</dict></plist>
PLIST
"${sign[@]}" "$fixture"
for architecture in arm64 x86_64; do
    lipo "$helper" -verify_arch "$architecture"
    lipo "$app/Contents/MacOS/OpenSkydive" -verify_arch "$architecture"
    lipo "$fixture/Contents/MacOS/CaptureBackdrop" -verify_arch "$architecture"
done
sparkle="$PWD/.build/artifacts/sparkle/Sparkle"
embedded="$app/Contents/Frameworks/Sparkle.framework"
ditto "$sparkle/Sparkle.xcframework/macos-arm64_x86_64/Sparkle.framework" "$embedded"
install -m 644 "$sparkle/LICENSE" "$app/Contents/Resources/Sparkle-LICENSE.txt"
cat > "$app/Contents/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
    <key>CFBundleExecutable</key><string>OpenSkydive</string>
    <key>CFBundleIdentifier</key><string>local.openskydive.desktop</string>
    <key>CFBundleName</key><string>OpenSkydive</string>
    <key>CFBundleIconFile</key><string>SkydiveAppIcon.icns</string>
    <key>CFBundlePackageType</key><string>APPL</string>
    <key>CFBundleShortVersionString</key><string>$version</string>
    <key>CFBundleVersion</key><string>$build</string>
    <key>SUFeedURL</key><string>https://github.com/tic-top/windive/releases/latest/download/appcast.xml</string>
    <key>SUPublicEDKey</key><string>$public_key</string>
    <key>SURequireSignedFeed</key><true/>
    <key>SURequireFeedBundleIdentifier</key><true/>
    <key>SUVerifyUpdateBeforeExtraction</key><true/>
    <key>SUAllowsKeyRotationBeforeExtraction</key><false/>
    <key>SUAllowsPackageUpdates</key><false/>
    <key>SUEnableAutomaticChecks</key><true/>
    <key>SUAutomaticallyUpdate</key><true/>
    <key>SUScheduledCheckInterval</key><integer>21600</integer>
    <key>LSMinimumSystemVersion</key><string>14.0</string>
    <key>NSHighResolutionCapable</key><true/>
    <key>NSMicrophoneUsageDescription</key><string>OpenSkydive uses your mic for voice control. If it can hear a private conversation, get everyone’s permission first.</string>
</dict>
</plist>
PLIST
for component in "$embedded"/Versions/Current/{XPCServices/*.xpc,Autoupdate,Updater.app}; do
    "${sign[@]}" "$component"
done
"${sign[@]}" "$embedded"
"${sign[@]}" --entitlements clients/macos/OpenSkydive.entitlements "$app"
codesign --verify --deep --strict "$app"
printf '%s\n' "$app"
