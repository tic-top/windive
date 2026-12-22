#!/bin/bash
set -euo pipefail

if [[ $# -ne 2 || $1 != /*/Windive\ RTC.app || ! $2 =~ ^[0-9]+\.[0-9]+\.[0-9]+-beta\.[1-9][0-9]*$ ]]; then
    echo 'Expected an absolute preview bundle path and x.y.z-beta.N.' >&2
    exit 2
fi
: "${WINDIVE_MAC_IDENTITY:?Set a Developer ID Application signing identity}"
cd "$(dirname "$0")/.."
app=$1
plist="$app/Contents/Info.plist"
resources="$app/Contents/Resources"
helper="$app/Contents/MacOS/windive-rtc"
[[ $(plutil -extract CFBundleShortVersionString raw -o - "$plist") == "${2%%-*}" ]]
plutil -replace CFBundleIdentifier -string local.windive.unified.preview "$plist"
plutil -replace CFBundleName -string 'Windive RTC' "$plist"
plutil -insert CFBundleDisplayName -string 'Windive RTC Beta' "$plist"
plutil -insert WindivePreviewVersion -string "$2" "$plist"
plutil -remove SUFeedURL "$plist"
plutil -replace SUEnableAutomaticChecks -bool NO "$plist"
plutil -replace SUAutomaticallyUpdate -bool NO "$plist"

for binary in "$app/Contents/MacOS/OpenSkydive" "$helper"; do
    for architecture in arm64 x86_64; do
        lipo "$binary" -verify_arch "$architecture"
    done
    if LC_ALL=C grep -aFq "$HOME/" "$binary"; then
        echo 'Local home path remains in a preview executable.' >&2
        exit 1
    fi
done
node tools/release-rtc-notices.mjs "$resources/RTC-ThirdPartyNotices.txt"
codesign --force --options runtime --timestamp --sign "$WINDIVE_MAC_IDENTITY" --entitlements clients/macos/OpenSkydive.entitlements "$app"
codesign --verify --deep --strict "$app"
