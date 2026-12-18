#!/bin/bash
set -euo pipefail

if [[ $# -ne 3 || ! $1 =~ ^[0-9]+\.[0-9]+\.[0-9]+(-beta\.[1-9][0-9]*)?$ || ! $2 =~ ^[1-9][0-9]*$ || -z $3 || -e $3 ]]; then
    echo "Usage: $0 <version x.y.z[-beta.N]> <positive build number> <new output directory>" >&2
    exit 2
fi
if [[ $1 == *-beta.* && -z ${WINDIVE_MAC_IDENTITY:-} ]]; then
    echo 'Preview packaging requires a Developer ID signing identity.' >&2
    exit 2
fi
if [[ -n ${WINDIVE_MAC_IDENTITY:-}${WINDIVE_NOTARY_PROFILE:-}${WINDIVE_NOTARY_KEY_CONFIG:-} ]]; then
    : "${WINDIVE_MAC_IDENTITY:?Set a Developer ID Application signing identity}"
    if [[ -n ${WINDIVE_NOTARY_KEY_CONFIG:-} && -z ${WINDIVE_NOTARY_PROFILE:-} ]]; then
        config_value() {
            sed -nE "s/^[[:space:]]*(export[[:space:]]+)?$1[[:space:]]*=[[:space:]]*//p" "$WINDIVE_NOTARY_KEY_CONFIG" | tail -1 |
                sed -e 's/[[:space:]]*$//' -e 's/^"\(.*\)"$/\1/' -e "s/^'\(.*\)'\$/\1/" -e "s|^~/|$HOME/|"
        }
        key_id=$(config_value ASC_KEY_ID)
        issuer=$(config_value ASC_ISSUER_ID)
        key_path=$(config_value ASC_KEY_PATH)
        key_path=${key_path:-$HOME/.appstoreconnect/private_keys/AuthKey_$key_id.p8}
        [[ -n $key_id && -n $issuer && -r $key_path ]] || { echo 'Incomplete App Store Connect API key configuration' >&2; exit 1; }
        auth=(--key "$key_path" --key-id "$key_id" --issuer "$issuer")
    elif [[ -n ${WINDIVE_NOTARY_PROFILE:-} && -z ${WINDIVE_NOTARY_KEY_CONFIG:-} ]]; then
        auth=(--keychain-profile "$WINDIVE_NOTARY_PROFILE")
    else
        echo 'Set exactly one of WINDIVE_NOTARY_PROFILE and WINDIVE_NOTARY_KEY_CONFIG' >&2
        exit 1
    fi
fi
version=$1
build=$2
mkdir -p "$(dirname "$3")"
output="$(cd "$(dirname "$3")" && pwd)/$(basename "$3")"
cd "$(dirname "$0")/.."
work=$(mktemp -d "$(dirname "$output")/.windive.XXXXXXXX")
trap 'rm -rf "$work"' EXIT
set --
if [[ $version == *-beta.* ]]; then set -- --unified; fi
WINDIVE_VERSION=${version%%-*} WINDIVE_BUILD=$build WINDIVE_MAC_OUTPUT="$work" ./build.sh "$@"
assets="$work/assets"
mkdir "$assets"
app="$work/OpenSkydive.app"
base=Windive-macos-universal
if [[ $version == *-beta.* ]]; then
    base=Windive-RTC-macos-universal
    mv "$app" "$work/Windive RTC.app"
    app="$work/Windive RTC.app"
    bash tools/release-beta-mac.sh "$app" "$version"
fi
dmg="$base.dmg"
if [[ -n ${WINDIVE_MAC_IDENTITY:-} ]]; then
    codesign --verify --deep --strict -R='anchor apple generic and certificate leaf[field.1.2.840.113635.100.6.1.13] exists' "$app"
    mkdir "$work/disk"
    ditto "$app" "$work/disk/${app##*/}"
    ln -s /Applications "$work/disk/Applications"
    hdiutil create -volname "Windive $version" -format UDZO -srcfolder "$work/disk" "$work/$dmg"
    codesign --force --timestamp --sign "$WINDIVE_MAC_IDENTITY" "$work/$dmg"
    codesign --verify "$work/$dmg"
    submission="$work/notary.json"
    xcrun notarytool submit "$work/$dmg" "${auth[@]}" --output-format json > "$submission"
    id=$(plutil -extract id raw -o - "$submission")
    printf 'Apple notarization submission: %s\n' "$id"
    xcrun notarytool wait "$id" "${auth[@]}" --timeout 3h --output-format json > "$submission"
    if [[ $(plutil -extract status raw -o - "$submission") != Accepted ]]; then
        xcrun notarytool log "$id" "${auth[@]}" >&2
        exit 1
    fi
    xcrun stapler staple "$work/$dmg"
    xcrun stapler validate "$work/$dmg"
    hdiutil verify "$work/$dmg"
    xcrun stapler staple "$app"
    xcrun stapler validate "$app"
    syspolicy_check distribution "$app"
    spctl --assess --type execute "$app"
fi
ditto -c -k --sequesterRsrc --keepParent "$app" "$assets/$base.zip"
if [[ -n ${WINDIVE_MAC_IDENTITY:-} ]]; then
    mv "$work/$dmg" "$assets/"
fi
mv "$assets" "$output"
