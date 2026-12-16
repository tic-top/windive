#!/bin/bash
set -euo pipefail

if [[ $# -ne 3 || ! $1 =~ ^[0-9]+\.[0-9]+\.[0-9]+$ || ! $2 =~ ^[1-9][0-9]*$ || -z $3 || -e $3 ]]; then
    echo "Usage: $0 <version x.y.z> <positive build number> <new output directory>" >&2
    exit 2
fi
version=$1
build=$2
if [[ -n ${WINDIVE_MAC_IDENTITY:-} || -n ${WINDIVE_NOTARY_PROFILE:-} ]]; then
    : "${WINDIVE_MAC_IDENTITY:?Set a Developer ID Application signing identity}"
    : "${WINDIVE_NOTARY_PROFILE:?Set the name of an existing notarytool keychain profile}"
fi
mkdir -p "$(dirname "$3")"
output="$(cd "$(dirname "$3")" && pwd)/$(basename "$3")"
key="${WINDIVE_KEYS_DIR:-$HOME/.config/windive/signing}/macos.key"
[[ -r $key ]] || { echo 'Missing macos.key in WINDIVE_KEYS_DIR' >&2; exit 1; }
key="$(cd "$(dirname "$key")" && pwd)/macos.key"
cd "$(dirname "$0")/.."
work=$(mktemp -d "$(dirname "$output")/.windive.XXXXXXXX")
trap 'rm -rf "$work"' EXIT
WINDIVE_VERSION=$version WINDIVE_BUILD=$build WINDIVE_MAC_OUTPUT="$work" ./build.sh
archive=Windive-macos-universal.zip
prefix="https://github.com/tic-top/windive/releases/download/v$version/"
assets="$work/assets"
mkdir "$assets"
if [[ -n ${WINDIVE_MAC_IDENTITY:-} ]]; then
    app="$work/OpenSkydive.app"
    codesign --verify --deep --strict -R='anchor apple generic and certificate leaf[field.1.2.840.113635.100.6.1.13] exists' "$app"
    ditto -c -k --keepParent "$app" "$work/submission.zip"
    xcrun notarytool submit "$work/submission.zip" --keychain-profile "$WINDIVE_NOTARY_PROFILE" --wait
    xcrun stapler staple "$app"
    xcrun stapler validate "$app"
    syspolicy_check distribution "$app"
    spctl --assess --type execute "$app"
fi
ditto -c -k --keepParent "$work/OpenSkydive.app" "$assets/$archive"
bin="$PWD/.build/artifacts/sparkle/Sparkle/bin"
feed="$assets/appcast.xml"
"$bin/generate_appcast" --ed-key-file "$key" --download-url-prefix "$prefix" --maximum-deltas 0 -o "$feed" "$assets"
"$bin/sign_update" --ed-key-file "$key" --verify "$feed"
signature=$(xmllint --nonet --xpath 'string(/rss/channel/item/enclosure/@*[local-name()="edSignature"])' "$feed")
[[ -n $signature ]] || { echo 'Missing archive signature. Check macos.key against updates/macos-public.txt.' >&2; exit 1; }
"$bin/sign_update" --ed-key-file "$key" --verify "$assets/$archive" "$signature"
[[ $(xmllint --nonet --xpath 'string(/rss/channel/item/enclosure/@url)' "$feed") == "$prefix$archive" ]] || { echo 'Unexpected update URL' >&2; exit 1; }
(cd "$assets" && shasum -a 256 "$archive" > "$archive.sha256")
mv "$assets" "$output"
printf 'Verified macOS assets for v%s (build %s): %s\n' "$version" "$build" "$output"
