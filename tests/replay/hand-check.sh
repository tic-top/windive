#!/usr/bin/env bash
# Hands-on check of hover, wheel distance and the model arrow on the real Mac desktop, for comparison
# with Windows (clients/windows/README.md, "手动检查"). Run it yourself: it moves the real pointer and shares
# the real screen. Type any task in the OpenSkydive composer to start.
#   bash tests/replay/hand-check.sh            # APP=dist/OpenSkydive.app OUT=traces/hand-check-mac PORT=8790
#   bash tests/replay/hand-check.sh --dry-run  # print the commands only
set -euo pipefail
cd "$(dirname "$0")/../.."
replay=tests/replay
if [[ "${1:-}" == --dry-run ]]; then
    node "$replay/gateway.mjs" --script "$replay/hand-check.mjs" --dry-run
    exec node "$replay/hand-check.mjs" --self-test
fi
app=${APP:-dist/OpenSkydive.app}
out=${OUT:-traces/hand-check-mac}
port=${PORT:-8790}
[[ -d "$replay/node_modules/werift" ]] || npm ci --prefix "$replay" --silent
mkdir -p "$(dirname "$out")"
rm -rf "$out"
node "$replay/gateway.mjs" --script "$replay/hand-check.mjs" --out "$out" --port "$port" --once > "$out.gateway.log" &
gateway=$!
sleep 1
open -a Safari "http://127.0.0.1:$port/"
echo "Safari: press Ctrl-Cmd-F for full screen. OpenSkydive: finish the setup on first run, type any task, click Send, then let go of the mouse."
echo "If the OpenSkydive bar covers a target, drag it into the dashed box in the middle of the page (a window over a target takes its hover)."
echo "Keep your hands off the trackpad until the takeover step: at T3 scroll with two fingers on the trackpad (or move a mouse)."
SKYDIVE_SIGNAL="http://127.0.0.1:$port/realtime/sd" SKYDIVE_TRACE="$out/client" SKYDIVE_TRACE_VIDEO=0 "$app/Contents/MacOS/OpenSkydive" &
client=$!
wait "$gateway" || true
kill "$client" 2>/dev/null || true
cat "$out.gateway.log"
node "$replay/hand-check.mjs" --summary "$out"
node "$replay/compare.mjs" --out "$out.html" "macOS=$out"
open "$out.html"
echo "trace: $out"
