# Input equivalence fixtures

A differential test of the two input adapters. `equivalence_fixtures.rs` generates the
seeded command lists here (`seed-N.json`: display geometry plus raw `computer.*` commands,
including out-of-range moves, holds across steps, drags and releases) and hand-picked rule
lists (`rules-held.json`: the held-input rules of `core/src/commands/held.rs`). Each adapter runs
them in dry-run mode and writes one canonical trace:

- macOS: `OpenSkydive --equivalence-probe <fixture> <out>`. `RealtimeInput(record:)` hands
  its CGEvents to the probe instead of posting them; motion uses the virtual clock.
- Windows: `Tests/WindowsEquivalence` (runs on any OS). `RealtimePointer` drives a recording
  host; `Desktop.HeldInput.Recording` and `Desktop.PlanAtPointer` give the `SendInput`
  records the real host would send.

A trace step is `{i, action, error, pointer, events}`: the core's neutral action for that
platform after the held-input rules (core `settle`; null when refused), whether the adapter failed, the pointer frame pixel afterwards, and the OS input as
`{button, down, at}`, `{drag_to}`, `{wheel: [right, up], at}`, `{key, down, mods}`, `{text}`,
`{sleep_ms}`. `scripts/equivalence-check.mjs` compares: failure, action (keys aside), pointer events,
pointer, held key count, and that each side's key events are exactly its own core action
(the keymap, `core/KEYMAP.md`, decides the keys). `known-differences.json` holds the
platform differences as data; nothing else is excused.

`expected/` holds the committed traces; `bash scripts/equivalence-check.sh` fails when either changes.

    bash scripts/equivalence-check.sh               # macOS: both adapters, compare, goldens
    bash scripts/equivalence-check.sh --windows     # Windows: its adapter vs the committed traces
    UPDATE_TRACES=1 bash scripts/equivalence-check.sh
    cd core && SKYDIVE_REGENERATE=1 cargo test --test equivalence_fixtures
