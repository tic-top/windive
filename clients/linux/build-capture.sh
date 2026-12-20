set -euo pipefail
cd "$(dirname "$0")/../.."
revision=1337acd67440b6a2463724e3be6c0294875066b2
upstream=${TAILREMOTE_DIR:?Set TAILREMOTE_DIR to the pinned TailRemote checkout}
head=$(git -C "$upstream" rev-parse HEAD)
changes=$(git -C "$upstream" status --porcelain --untracked-files=all)
if [[ $head != "$revision" || -n $changes ]]; then
    echo "Use a clean TailRemote checkout at $revision" >&2
    exit 1
fi
compiler=${CC:-cc}
if [[ ${1:-} == --test ]]; then
    temporary=$(mktemp -d)
    trap 'rm -rf "$temporary"' EXIT
    cargo build --release --locked --lib --manifest-path core/Cargo.toml --target-dir .build/tailrtc/capture-test-core
    "$compiler" -std=gnu11 -D_GNU_SOURCE -Wall -Wextra -Werror -Icore/include -I"$upstream/linux/include" \
        -I"$upstream/linux/src/capture" clients/linux/capture.test.c \
        .build/tailrtc/capture-test-core/release/libSkydiveCore.a -pthread -ldl -lm -o "$temporary/capture-test"
    "$temporary/capture-test"
    exit 0
fi
if [[ $(uname -s) != Linux ]]; then
    echo 'Build windive-capture on Linux' >&2
    exit 1
fi
for tool in cargo "$compiler" pkg-config wayland-scanner tar; do command -v "$tool" >/dev/null; done
pkg-config --exists wayland-client wayland-protocols
protocols=$(pkg-config --variable=pkgdatadir wayland-protocols)
output=$PWD/.build/tailrtc/target/release
mkdir -p "$output"
temporary=$(mktemp -d "$PWD/.build/tailrtc/capture.XXXXXXXX")
trap 'rm -rf "$temporary"' EXIT
git -C "$upstream" archive "$revision" LICENSE linux/include linux/protocols linux/src/{capture,encoder,tr_json.c,tr_json.h,tr_proc.c} | tar -xf - -C "$temporary"
src=$temporary/linux/src

protocol() {
    wayland-scanner client-header "$1" "$temporary/$2-client-protocol.h"
    wayland-scanner private-code "$1" "$temporary/$2-protocol.c"
}
protocol "$temporary/linux/protocols/wlr-screencopy-unstable-v1.xml" wlr-screencopy-unstable-v1
protocol "$protocols/unstable/linux-dmabuf/linux-dmabuf-unstable-v1.xml" linux-dmabuf-unstable-v1
protocol "$protocols/unstable/idle-inhibit/idle-inhibit-unstable-v1.xml" idle-inhibit-unstable-v1

sed -i '/tr_capture_wake_dpms();/d; /tr_capture_sync_cursor_hide(cap);/d' "$src"/capture/tr_capture_{hypr,wayland}.c
sed -i '
    /cap->monitor_hz = cap->outputs\[0\].refresh_hz;/,/return cap->outputs\[0\].output;/c\
    return NULL;
    /if (cap->compositor && cap->idle_inhibit_mgr) {/,/^    }$/d
    /    (void)data; (void)reg; (void)name;/c\
    (void)reg;\
    tr_capture_t *cap = data;\
    for (int index = 0; index < cap->output_count; ++index) {\
        if (cap->outputs[index].global_name == name && cap->outputs[index].output == cap->target_output)\
            atomic_store(\&cap->stop_req, true);\
    }
' "$src/capture/tr_capture_wayland.c"
if grep -Fq 'return cap->outputs[0].output;' "$src/capture/tr_capture_wayland.c"; then
    echo 'Refusing to build with implicit display fallback' >&2
    exit 1
fi
sed -i '/else if (h264_profile_idc == 66)/,/num_candidates = 3;/s/num_candidates = 3;/num_candidates = 1;/' "$src/encoder/tr_vaapi_device.c"

cargo build --release --locked --manifest-path core/Cargo.toml --target-dir .build/tailrtc/capture-core
read -ra includes <<< "$(pkg-config --cflags wayland-client)"
read -ra libraries <<< "$(pkg-config --libs wayland-client)"
"$compiler" -O2 -std=gnu11 -D_GNU_SOURCE -DTAILREMOTE_HAS_VAAPI=1 -ffunction-sections -fdata-sections \
    -Icore/include -I"$temporary/linux/include" -I"$temporary" -I"$src" -I"$src/capture" "${includes[@]}" \
    clients/linux/capture.c "$src"/{tr_proc,tr_json}.c "$src"/capture/*.c "$src"/encoder/*.c "$temporary"/*-protocol.c \
    .build/tailrtc/capture-core/release/libSkydiveCore.a -Wl,--gc-sections "${libraries[@]}" -pthread -ldl -lm \
    -o "$temporary/windive-capture"
cp "$temporary/LICENSE" "$output/TailRemote-AGPL-3.0.txt"
mv "$temporary/windive-capture" "$output/windive-capture"
