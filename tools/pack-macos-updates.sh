#!/bin/bash
set -euo pipefail

if [[ $# -eq 4 && $1 == --from-distribution && -d $3 ]]; then
    version=$2
    distribution="$(cd "$3" && pwd)"
    destination=$4
elif [[ $# -eq 3 && $2 =~ ^[1-9][0-9]*$ ]]; then
    version=$1
    build=$2
    destination=$3
else
    printf 'Usage: %s <version x.y.z> <build number> <new output directory>\n' "$0" >&2
    printf '       %s --from-distribution <version x.y.z> <package directory> <new output directory>\n' "$0" >&2
    exit 2
fi
[[ $version =~ ^[0-9]+\.[0-9]+\.[0-9]+$ && -n $destination && ! -e $destination ]] || exit 2
mkdir -p "$(dirname "$destination")"
output="$(cd "$(dirname "$destination")" && pwd)/$(basename "$destination")"
key="${WINDIVE_KEYS_DIR:-$HOME/.config/windive/signing}/macos.key"
[[ -r $key ]] || { echo 'Missing macos.key in WINDIVE_KEYS_DIR' >&2; exit 1; }
key="$(cd "$(dirname "$key")" && pwd)/macos.key"
cd "$(dirname "$0")/.."
work=$(mktemp -d "$(dirname "$output")/.windive.XXXXXXXX")
trap 'rm -rf "$work"' EXIT
if [[ -z ${distribution:-} ]]; then
    distribution="$work/distribution"
    bash tools/package-macos.sh "$version" "$build" "$distribution"
fi
assets="$work/assets"
mkdir "$assets"
archive=Windive-macos-universal.zip
dmg=Windive-macos-universal.dmg
prefix="https://github.com/tic-top/windive/releases/download/v$version/"
cp "$distribution/$archive" "$assets/"
if [[ ! -d .build/artifacts/sparkle/Sparkle/bin ]]; then
    swift package --disable-automatic-resolution resolve
fi
bin="$PWD/.build/artifacts/sparkle/Sparkle/bin"
feed="$assets/appcast.xml"
"$bin/generate_appcast" --ed-key-file "$key" --download-url-prefix "$prefix" --maximum-deltas 0 -o "$feed" "$assets"
"$bin/sign_update" --ed-key-file "$key" --verify "$feed"
signature=$(xmllint --nonet --xpath 'string(/rss/channel/item/enclosure/@*[local-name()="edSignature"])' "$feed")
[[ -n $signature ]] || { echo 'Missing archive signature. Check macos.key against updates/macos-public.txt.' >&2; exit 1; }
"$bin/sign_update" --ed-key-file "$key" --verify "$assets/$archive" "$signature"
[[ $(xmllint --nonet --xpath 'string(/rss/channel/item/enclosure/@url)' "$feed") == "$prefix$archive" ]] || { echo 'Unexpected update URL' >&2; exit 1; }
(cd "$assets" && shasum -a 256 "$archive" > "$archive.sha256")
if [[ -f $distribution/$dmg ]]; then
    cp "$distribution/$dmg" "$assets/"
fi
mv "$assets" "$output"
printf 'Verified macOS update assets for v%s: %s\n' "$version" "$output"
