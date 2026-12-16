# Commands: how the clients differed

The core (`src/commands`) follows the behaviour rule in `README.md` (行为基准):
the Swift client is the reference. Both clients now run the same queue, drafts,
safety checks, receipts, freshness, confirmation rules, action translation and
keymap.

Each row gives the macOS (Swift) behaviour, the Windows (C#) behaviour before
the move to the core, and what the core does now. Nearly every row is a change
on Windows only. macOS changes only in the "Unknown key names" row, and in that
row Swift was already the stricter side.

## Batches and queue

| Topic | macOS | Windows | Core |
|---|---|---|---|
| Batches | `computer.commands` with `batch_seq` required (`RealtimeEvents.swift` `acceptBatch`) | also accepted a bare update array, with a 100-command limit | `batch_seq` required. The legacy path and its limit are gone |
| Withdrawing the active command | the active action is cancelled and reports `skipped user_input`. Queued commands keep their place unless they lose their pointer target | the active action was not reported, and queued target users were skipped as `user_input` | Swift. A command behind it that needs the lost target is `skipped unsupported` |
| Input invalidated while an input action runs | `RealtimeInput.invalidatePointer` bumps the revision, so the move, click, key or wait in flight stops (`RealtimeCommands.swift` `perform`) | only held input was released | Swift: `invalidatePointer` also cancels an input action in flight (not inspect or confirm) |
| Release chain | withdrawing a `release` removes the holds and pointer commands since the last release (`RealtimeEvents.swift`) | also removed `hotkey` | Swift (no `hotkey`) |
| Refused commands | `skipped` receipts are sent as soon as the batch arrives | reported in queue order | Swift: receipts for refused commands come before the results of accepted ones |
| `ready` without `command` | the batch fails | `skipped unsupported` | Swift: `incompleteCommand`, no receipt |
| Integral floats (`100.0`) | count as integers (`NSNumber as? Int`) | rejected (`TryGetInt64`) | Swift |

## Fields and actions

| Topic | macOS | Windows | Core |
|---|---|---|---|
| Action set | Swift enum | ad-hoc pointer JSON | A closed, versioned set (`ACTION_VERSION` 1: move, click, drag, scroll, key, text, hold, release, wait, finish). Swift handles it in an enum switch with no `default`. C# uses a switch expression with a throwing default, and a test checks every kind |
| Scroll | `dx` and `dy` default to 0; refused when both are 0; clamped to ±1600 | both fields required | Swift |
| Held input | `RealtimeInput.execute` refused text while keys were held, a hotkey while holding, and a key whose key code was held | `HeldInput.TryApply` decided on Windows virtual keys, so hold ⌘ + press ⌘ (both Ctrl) was accepted, and never refused a hotkey | Swift's rules, decided in Mac key names by the core (`held.rs`, op `settle`) for both; held platform keys are dropped from chords |
| Scroll distance | pixel scroll events: points | the points were sent as raw wheel delta, so 120 points was one notch | Windows sends the core's `wheelDelta`: 100 points per notch at the user's lines per notch (`wheel.rs`), fractions carried |
| `{"button": null}` | refused | treated as left | Refused |
| `hold` with no key | refused | sent a key-less hold | Refused. A hold takes one chord (macOS: or one character) |
| Several key fields (`key` and `name`) | refused | `key` won | Refused: a key command carries exactly one of `key`, `name`, `character` |
| Key parts | `Desktop.shortcut` trims each part | trimmed with a wider set | One canonical parser (`keymap.rs`): trim, case-fold, drop `_`, aliases |
| Mac keys on Windows | n/a | `win`/`meta`→`cmd`, `alt`→`option` one to one. No F-keys, Insert or punctuation (`Desktop.cs` `Key`) | Per-platform table, `core/KEYMAP.md` (⌘C→Ctrl+C, ⌘Tab→Alt+Tab, ⌘Q→Alt+F4, `help`→Insert, Spaces→virtual desktops…). `Desktop.Key` knows f1–f24, Insert and OEM punctuation. Holds accept any key, not only modifiers |
| Unknown key names | the host fails when it presses the key | the host fails when it presses the key | Refused by the core as `unsupported` before anything is pressed. This row is the one behaviour change on macOS |

## Receipts, safety, freshness

| Topic | macOS | Windows | Core |
|---|---|---|---|
| Input ids | reject Cc, Cf and whitespace | rejected only whitespace and Cc | Swift (`history::json::identifier`) |
| Safety outcome | `blocked` and an unfinished check are separate errors | one error | `blocked` / `incomplete` |
| `interruptedAt` | reset after an accepted command | kept | Swift (`session::fresh`) |

## Confirmation and drafts

| Topic | macOS | Windows | Core |
|---|---|---|---|
| `confirm.cancel` before its `confirm` | `skipped review_cancelled`; the review still runs (`OpenSkydiveApp.swift` `runCommands`) | cancelled the review | Swift |
| More than one `confirm` pending | reviewed in turn | refused | Swift |
| Withdrawing or refusing a pending `confirm` | the session stops (`reviewStopped`) | `interrupted review_cancelled` receipts | Swift: the core returns `reviewStopped` and clears the queue. Windows stops and calls `ReviewCancelled` |
| Commands after approval | `RealtimeCommands.swift` binds the pointer and compares remapped pixels on unchanged geometry | `NativeCommands.cs` also checked current pointer binding, frame ownership, size and stamp | `reviewPermits` takes `command`, approved `targetX`/`targetY` and the host's `atTarget` observation. Only an absolute move to that pixel, click or drag while bound there, sleep or wait may proceed. An approval covers the reviewed action only, not later targets. Native geometry and freshness checks stay; both hosts verify the pointer |
| `ClearPreviews` | drafts only | also marked their ids withdrawn | Swift: a late `ready` still runs |
| Drafts while paused or checking | cleared | never created | Cleared |
| Unplaced drafts | stacked at the bottom left (`RealtimePreview.swift`) | at the origin | Stacked at the bottom left |
