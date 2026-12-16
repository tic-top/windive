# Commands: how the clients differed

The core (`src/commands`) follows the behaviour rule in `README.md` (行为基准).
Where the original Mac Skydive documents a behaviour, the
core follows it. Where the original is silent, the Swift client stands. Both
clients now run the same queue, drafts, safety checks, receipts, freshness,
confirmation rules, action translation and keymap.

Line numbers refer to the clients as they were before batch 3.
Each row gives the macOS (Swift) behaviour, the Windows (C#) behaviour, and what
the core does now. Nearly every row is a change on Windows only. macOS changes
only in the "Unknown key names" row, and in that row Swift was already the
stricter side.

## Batches and queue

| Topic | macOS | Windows | Core |
|---|---|---|---|
| Batches | `computer.commands` with `batch_seq` required (`RealtimeEvents.swift` `acceptBatch`) | also accepted a bare update array, with a 100-command limit (`NativeCommands.cs:40,264`) | `batch_seq` required. The legacy path and its limit are gone |
| Withdrawing the active command | the active action is cancelled and reports `skipped user_input` (`OpenSkydiveApp.swift:680`). Queued commands keep their place unless they lose their pointer target | the active action was not reported, and queued target users were skipped as `user_input` (`NativeCommands.cs:268-275`) | Swift. A command behind it that needs the lost target is `skipped unsupported` |
| Input invalidated while an input action runs | `RealtimeInput.invalidatePointer` bumps the revision, so the move, click, key or wait in flight stops (`RealtimeCommands.swift` `perform`) | only held input was released | Swift: `invalidatePointer` also cancels an input action in flight (not inspect or confirm) |
| Release chain | withdrawing a `release` removes the holds and pointer commands since the last release (`RealtimeEvents.swift:152-160`) | also removed `hotkey` (`NativeCommands.cs:367`) | Swift (no `hotkey`) |
| Refused commands | `skipped` receipts are sent as soon as the batch arrives (`OpenSkydiveApp.swift:488`) | reported in queue order | Swift: receipts for refused commands come before the results of accepted ones |
| `ready` without `command` | the batch fails | `skipped unsupported` | Swift: `incompleteCommand`, no receipt |
| Integral floats (`100.0`) | count as integers (`NSNumber as? Int`) | rejected (`TryGetInt64`, `NativeCommands.cs:283`) | Swift |

## Fields and actions

| Topic | macOS | Windows | Core |
|---|---|---|---|
| Action set | Swift enum | ad-hoc pointer JSON | A closed, versioned set (`ACTION_VERSION` 1: move, click, drag, scroll, key, text, hold, release, wait, finish). Swift handles it in an enum switch with no `default`. C# uses a switch expression with a throwing default, and a test checks every kind |
| Scroll | `dx` and `dy` default to 0; refused when both are 0; clamped to ±1600 | both fields required (`NativeCommands.cs:779`) | Swift |
| Held input | `RealtimeInput.execute` refused text while keys were held, a hotkey while holding, and a key whose key code was held | `HeldInput.TryApply` decided on Windows virtual keys, so hold ⌘ + press ⌘ (both Ctrl) was accepted, and never refused a hotkey | Swift's rules, decided in Mac key names by the core (`held.rs`, op `settle`) for both; held platform keys are dropped from chords |
| Scroll distance | pixel scroll events: points | the points were sent as raw wheel delta, so 120 points was one notch | Windows sends the core's `wheelDelta`: 100 points per notch at the user's lines per notch (`wheel.rs`), fractions carried |
| `{"button": null}` | refused | treated as left (`NativeCommands.cs:772`) | Refused |
| `hold` with no key | refused | sent a key-less hold (`NativeCommands.cs:821`) | Refused. A hold takes one chord (macOS: or one character) |
| Several key fields (`key` and `name`) | refused | `key` won | Refused (macOS baseline: one of `key`, `name`, `character`) |
| Key parts | `Desktop.shortcut` trims each part (`Desktop.swift:332`) | trimmed with a wider set (`NativeCommands.cs:828`) | One canonical parser (`keymap.rs`): trim, case-fold, drop `_`, aliases |
| Mac keys on Windows | n/a | `win`/`meta`→`cmd`, `alt`→`option` one to one (`NativeCommands.cs:508`). No F-keys, Insert or punctuation (`Desktop.cs` `Key`) | Per-platform table, `core/KEYMAP.md` (⌘C→Ctrl+C, ⌘Tab→Alt+Tab, ⌘Q→Alt+F4, `help`→Insert, Spaces→virtual desktops…). `Desktop.Key` knows f1–f24, Insert and OEM punctuation. Holds accept any key, not only modifiers |
| Unknown key names | the host fails when it presses the key | the host fails when it presses the key | Refused by the core as `unsupported` before anything is pressed. This row is the one behaviour change on macOS |

## Receipts, safety, freshness

| Topic | macOS | Windows | Core |
|---|---|---|---|
| Input ids | reject Cc, Cf and whitespace (`RealtimeEvents.swift:264`) | rejected only whitespace and Cc (`NativeCommands.cs:168`) | Swift (`history::json::identifier`) |
| Safety outcome | `blocked` and an unfinished check are separate errors | one error (`NativeCommands.cs:226`) | `blocked` / `incomplete` |
| `interruptedAt` | reset after an accepted command | kept (`NativeCommands.cs:71,128`) | Swift (`session::fresh`) |

## Confirmation and drafts

| Topic | macOS | Windows | Core |
|---|---|---|---|
| `confirm.cancel` before its `confirm` | `skipped review_cancelled`; the review still runs (`OpenSkydiveApp.swift` `runCommands`) | cancelled the review (`NativeCommands.cs:594`) | Swift; macOS baseline says "取消边界未知" |
| More than one `confirm` pending | reviewed in turn | refused (`NativeCommands.cs:306`) | Swift |
| Withdrawing or refusing a pending `confirm` | the session stops (`reviewStopped`) | `interrupted review_cancelled` receipts | Swift: the core returns `reviewStopped` and clears the queue. Windows stops and calls `ReviewCancelled` |
| Commands after approval | `RealtimeCommands.swift:213–223,397–405` binds the pointer and compares remapped pixels on unchanged geometry | `NativeCommands.cs:474–496` also checks current pointer binding, frame ownership, size and stamp | `reviewPermits` takes `command`, approved `targetX`/`targetY` and the host's `atTarget` observation. Only an absolute move to that pixel, click or drag while bound there, sleep or wait may proceed. Keep native geometry and freshness checks; both hosts verify the pointer. macOS baseline documents the original request, not subsequent permissions; use the Mac rule at `:394`. |
| `ClearPreviews` | drafts only | also marked their ids withdrawn (`NativeCommands.cs:233`) | Swift: a late `ready` still runs |
| Drafts while paused or checking | cleared | never created | Cleared |
| Unplaced drafts | stacked at the bottom left (`RealtimePreview.swift`) | at the origin | Stacked at the bottom left |
