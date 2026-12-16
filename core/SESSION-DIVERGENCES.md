# Session info, offer and NACK: how the clients differed

The core (`src/session_info.rs`, `src/nack.rs`) follows the behaviour rule in
`README.md` (行为基准): the Swift client is the reference. Line numbers are
from the clients as they were before the move to the core. Each line gives the
macOS (Swift) behaviour, the Windows (C#) behaviour, and what the core does.

## Session events

| Topic | macOS | Windows | Core |
|---|---|---|---|
| Label length | 120 grapheme clusters, `String.prefix(120)` (`RealtimeSessionInfo.swift:54`) | 120 Unicode scalars, `EnumerateRunes().Take(120)` (`RealtimeSessionInfo.cs:88`) | Graphemes, as a Swift `Character` |
| Missing or non-string `title` | ignored, `label_id` is still validated (`:49-55`) | same (`:84-85`) | Same: a missing title is not the empty string |
| Event ids | rejects Cc, Cf (U+200B, U+FEFF, …) and whitespace (`:31`) | rejects only Cc and whitespace, so U+200B and U+FEFF get through (`:56`) | Swift (`history::json::identifier`) |
| Event without `type` | ignored (`:35`) | throws (`:70`) | Ignored |
| `session.created` without `session` | ignored (`:38`) | throws (`:73`) | Ignored |
| `window_index` | any non-boolean integer ≥ 0 up to `Int.max`, including exact floats such as `2.0` (`:39-40`) | integers only, up to `int.MaxValue` (`:73`) | Swift |
| `telemetry.frame` `frame_id` | non-boolean, exact floats such as `3.0` accepted (`:58`) | integers only (`:91`) | Swift |
| Token counts | integers ≥ 0, floats and booleans rejected (`:9-12`) | same (`:65`) | Same |
| `tool.call` limit | 1024 distinct ids; the 1025th throws (`:46`) | same, checked after insert (`:79`) | Same |

## Offer

| Topic | macOS | Windows | Core |
|---|---|---|---|
| Builder | `SkydiveRealtimeSignal.Offer` (`SkydiveRealtime.swift:28-108`) | `RealtimeSessionInfo.Offer` (`RealtimeSessionInfo.cs:14-52`) | One `offer` op; the host passes `platform` and its options |
| Keyboard | `f1`–`f20`, `help` and `symbolic_hotkeys` `space_left`/`space_right` (`:36-39`) | `keys: []` (`:21`) | Both platforms declare the Mac keys and Spaces hotkeys; Windows presses each one's equivalent from the core keymap (`core/KEYMAP.md`: `help` is Insert, `space_left`/`space_right` are Win+Ctrl+Left/Right) |
| Synthetic runs | `--test-pattern` sends the full offer | `--realtime --pattern` sends no extensions, inspect, previews or drawing, and cannot resume (`:20,25,39`) | Option `minimal`, used only by the Windows pattern run, which cannot serve those features |
| Reasoning, ink, telemetry | settable; `frame_telemetry` only with `--latency-metrics` | fixed `medium`, ink on, no telemetry | Options with the Swift defaults |
| Session overrides | arbitrary fields merged before resume (`:79-96`) | not supported | Neither client accepts arbitrary overrides. Only the declared SD options and the native platform enter the offer. |
| Resume merge | keeps fields already in `session` (`:103`) | overwrites (`:42-43`) | Only the history core supplies `history` and `state_checkpoint`. Nonempty resume data must contain exactly those two objects; minimal offers reject it. |

## Official endpoint and ChatGPT session (Windows, 2026-12-16)

Lines below are from main 8d0f8a8 unless marked as this branch.

| Topic | macOS | Windows before | Now |
|---|---|---|---|
| Offer `platform` and User-Agent on the official endpoint | `macos`, `Skydive/1.0 (macOS) SkydiveEvents/1` (`SkydiveRealtime.swift:72`) | official endpoint refused before signaling (`Realtime.cs:167`, `windows.officialUnavailable`) | User decision (2026-12-16): Windows sends `platform: "macos"` and the macOS User-Agent to the official endpoint only (`Realtime.cs` `Signal`, this branch), so the model sees `computer.platform=macos`. Any other `SKYDIVE_SIGNAL` still gets `windows` and `Skydive/1.0 (Windows) SkydiveEvents/1`. |
| What `platform=macos` means for keys | the model names keys the Mac way | the same keys were declared under `windows` | Nothing changes on the wire: `Platform::keyboard` declares the same `f1`–`f20`, `help` and `space_left`/`space_right` for both platforms (`session_info.rs`, `offer.json`). The keymap does not read the offer: Windows asks it with `platform: "windows"` (`Windows/CommandCore.cs:310`), so ⌘ chords, `help` and the Spaces hotkeys become their Windows equivalents (core/KEYMAP.md). The model has no reason to name `win` or `f21`–`f24`, which only Windows accepts; a Mac Ctrl chord (`ctrl+a` as line start) stays Ctrl on Windows, as the generic rule in KEYMAP.md already says. |
| Where the session comes from | the Codex helper bundled in `/Applications/ChatGPT.app`, `app-server` `getAuthStatus` (`ChatGPTSession.swift:20-73`) | none | Same helper protocol (`Windows/ChatGPTSession.cs`, this branch). Windows has no single bundled path: `SKYDIVE_CODEX`, then the Codex install under `%LOCALAPPDATA%`, then PATH, then the WindowsApps alias. Neither client reads a credential file. |
| Account ID | decoded in Swift from the JWT payload (`ChatGPTSession.swift:75-84`; `-`/`_` swapped to the standard alphabet, so both alphabets were accepted) | none | Core `account` op (`session_info::account_id`, `tests/fixtures/session/account.json`): base64url only, padded or not (RFC 7515 section 2; a JWT never carries `+` or `/`), and an empty claim counts as missing, so no empty `ChatGPT-Account-ID` header is sent. |
| Setup account step | `requiresAccount` on the official endpoint shows "Sign in with ChatGPT" before the first session (`Onboarding.swift:22,37-43`; `setup.rs` `Step::Account`) | skipped (`setup.rs:122`, Mac only) | Kept: Windows still has no account step (`tests/fixtures/ui/setup.json` `win2`). It reads the session when a session starts and shows `windows.signedOut` or `windows.loginHelperMissing` then (`Realtime.cs` `Start`, this branch). |
| HTTP errors | `/realtime/sd HTTP {status} · {code} · {message}`, `unknown_error` and `notice.signalFailed` when the body has none, message cut to 400 graphemes; no redirects or cookies, 25 s (`SkydiveRealtime.swift:66-98`) | `EnsureSuccessStatusCode` (`Realtime.cs:459-460`) | Same text and limits on Windows; the request and its headers never enter an error. Answers without a session ID, `webrtc` transport or `v=0` SDP fail with `notice.invalidAnswer` on both. |
| History owner on the official endpoint | the token's account (`OpenSkydiveApp.swift:330-334`, `drafts.updateAccount`; history opened after the login is read, `openHistory`) | `SKYDIVE_ACCOUNT_ID` | The token's account, as on macOS (this branch): `Realtime.cs` `Start` reads the login, then reopens the history (`OpenHistory`) with the core `account` op's result as owner, so the official endpoint gets resumable checkpoints and recent prompts. A checkpoint from the last window resumes only for the account it was made for, else the session stops with `notice.resumeInvalid` (macOS `checkHistory`). Recent prompts of another (or no) account are dropped first (`drafts.updateAccount`). If `SKYDIVE_ACCOUNT_ID` is set and differs from the token's account, the session does not start (`notice.draftInvalid`), so history and checkpoints never go to another account. Other gateways keep `SKYDIVE_ACCOUNT_ID` as owner, opened in the window's constructor. |

## NACK

| Topic | macOS | Windows | Core |
|---|---|---|---|
| What is tracked | each physical pointer, keyboard and button/scroll input, with a quiet period, per activity; lines are sent before the next frame that is submitted (`RealtimeNack.swift:58-109`) | one `scope=all since=T latest=T` line at the moment control pauses (`RealtimeControls.cs:162-166`) | Mac tracker. Windows records raw input (`WM_INPUT`) and sends NACK lines before frames, like macOS |
| Time base | `CMTime` relative to `RealtimeInspection.origin`, rounded half away from zero to µs | `Stopwatch` seconds since `origin`, `F6` | Integer ns relative to the capture origin; the core rounds half away from zero |
| `held_modifiers` | Mac key codes mapped to names in Swift (`:40-56`) | names from `NativeCommands.HeldModifiers` | Host passes names; the key-code tables stay native |
| Failed send | lines are not marked as sent and repeat on the next frame (`:92-95`) | not applicable | Host calls `sent` only after a successful send |

What stays host-specific: macOS keeps streaming while the user acts, so lines
go out before the next frame. Windows pauses video on a physical takeover
(product choice, `Windows/README.md`), so at the pause it asks the core for the
pending lines with the pause time and sends them at once; the first frame after
resuming closes the boundaries. Windows counts only `WM_INPUT` with a device
handle (physical input; the model's SendInput has none) and skips input while
its control window has focus, as the macOS global monitor skips its own app.
macOS counts every event without `RealtimeInput.marker`, so a trackpad's motion
(`pointer`), clicks, taps and two-finger scrolls (`.scrollWheel`, `all`) count.
A Windows precision touchpad's scrolls and taps reach apps without a device
handle, like SendInput, so Windows counts its HID digitizer reports instead
(`Windows/RawInput.cs`), and only when something changes, as a trackpad sends
macOS events only then: a finger moving half a millimetre (1/200 of the pad's
X range) is `pointer`; two or more fingers moving, a finger added or lifted
while another touches, the lift that ends a multi-finger scroll, the pad's
button going down or up, or a tap (a still finger lifting within 300 ms) are
`all`. Fingers resting still, a touch-down and palms (no Confidence) do not
count. What remains different: two-finger pinch and rotate and three- or
four-finger swipes count on Windows (`all`), since HID reports cannot tell them
from a two-finger scroll, while macOS does not monitor gesture events.
Windows has no quiet-period setting (0), macOS reads
`skydive.<category>QuietPeriodMilliseconds`.
