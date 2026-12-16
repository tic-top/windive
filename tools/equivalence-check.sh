#!/usr/bin/env bash
# Differential test of the two input adapters (core/tests/fixtures/equivalence/README.md).
# Runs every fixture through the macOS adapter (OpenSkydive --equivalence-probe) and the
# Windows adapter (tests/WindowsEquivalence) in dry-run mode, then diffs the canonical
# traces with equivalence-check.mjs. Nothing reaches the desktop.
#
#   bash tools/equivalence-check.sh            # macOS: build, run both, compare, check goldens
#   bash tools/equivalence-check.sh --windows  # any OS: run only the Windows adapter and compare
#                                        # with the committed traces (macOS and Windows)
#   SKIP_BUILD=1 ...                     # reuse dist/OpenSkydive.app
#   UPDATE_TRACES=1 ...                  # rewrite the committed traces after a deliberate change
set -euo pipefail
cd "$(dirname "$0")/.."
export PATH="/opt/homebrew/opt/rustup/bin:$HOME/.cargo/bin:$PATH"
fixtures=core/tests/fixtures/equivalence
golden=$fixtures/expected
dotnet=${DOTNET:-$(command -v dotnet || echo /private/tmp/dotnet-sdk/dotnet)}
out=$(mktemp -d)
trap 'rm -rf "$out"' EXIT
mkdir -p "$out/macos" "$out/windows"

(cd core && cargo test --quiet --test equivalence_fixtures >/dev/null) || {
  echo "fixtures are stale: SKYDIVE_REGENERATE=1 cargo test --test equivalence_fixtures (in core/)" >&2; exit 1; }

# The official fixtures are derived from the committed recordings; they must be current.
node "$fixtures/official.mjs" "$out" tests/replay/fixtures/official-* traces/official-*
for derived in "$out"/official-*.json; do
  cmp -s "$derived" "$fixtures/$(basename "$derived")" || {
    echo "stale $(basename "$derived"): node $fixtures/official.mjs $fixtures tests/replay/fixtures/official-* traces/official-*" >&2; exit 1; }
done
rm -f "$out"/official-*.json

"$dotnet" build tests/WindowsEquivalence -c Release -v q -nologo >/dev/null
pairs=()
for fixture in "$fixtures"/{seed,official,rules}-*.json; do pairs+=("$fixture" "$out/windows/$(basename "$fixture")"); done
"$dotnet" tests/WindowsEquivalence/bin/Release/net8.0/WindowsEquivalence.dll "${pairs[@]}"

if [[ "${1:-}" == "--windows" ]]; then
  mac=$golden/macos
else
  [[ -n "${SKIP_BUILD:-}" ]] || ./build.sh >/dev/null
  for fixture in "$fixtures"/{seed,official,rules}-*.json; do
    dist/OpenSkydive.app/Contents/MacOS/OpenSkydive --equivalence-probe "$fixture" "$out/macos/$(basename "$fixture")"
  done
  mac=$out/macos
fi

node tools/equivalence-check.mjs "$fixtures" "$mac" "$out/windows"

# The traces themselves are goldens: a change in either adapter's output shows up in review.
for side in macos windows; do
  [[ "$side" == macos && "${1:-}" == "--windows" ]] && continue
  for trace in "$out/$side"/*.json; do
    node -e 'const f=require("fs");const s=(v)=>Array.isArray(v)?v.map(s):v&&typeof v==="object"?Object.fromEntries(Object.keys(v).sort().map(k=>[k,s(v[k])])):v;f.writeFileSync(process.argv[1],JSON.stringify(s(JSON.parse(f.readFileSync(process.argv[1],"utf8"))),null,1)+"\n")' "$trace"
  done
  if [[ -n "${UPDATE_TRACES:-}" ]]; then
    mkdir -p "$golden/$side" && cp "$out/$side"/*.json "$golden/$side/"
  elif ! diff -r "$golden/$side" "$out/$side" >/dev/null; then
    echo "✗ $side traces differ from $golden/$side (UPDATE_TRACES=1 after a deliberate change):" >&2
    diff -r "$golden/$side" "$out/$side" | head -20 >&2
    exit 1
  fi
done
echo "equivalence: both adapters agree on every fixture"
