# Session info, offer and NACK: how the clients differed

The core (`src/session_info.rs`, `src/nack.rs`) follows the behaviour rule in
`README.md` (行为基准): the original Mac Skydive wins where
it is documented, and the Swift client stands where it is not. Lines below are
from the clients as they were before batch 4. Each line gives the
macOS (Swift) behaviour, the Windows (C#) behaviour, and what the core does.

## Linux view-only transport

The experimental Linux host only offers `minimal` sessions and advertises no keyboard keys, symbolic hotkeys or command extensions. The transport and session ID check follow the desktop baseline. The Linux platform name and restricted capabilities are local choices, not evidence of service support. The Mac and Windows offers are unchanged. See `tests/fixtures/session/offer.json` and `src/session_info.rs`.

## Session events

| Topic | macOS | Windows | Core |
|---|---|---|---|
| Label length | 120 grapheme clusters, `String.prefix(120)` (`RealtimeSessionInfo.swift:54`) | 120 Unicode scalars, `EnumerateRunes().Take(120)` (`RealtimeSessionInfo.cs:88`) | Graphemes. macOS baseline says "限 120 字符", and the original is Swift, where a character is a grapheme |
| Missing or non-string `title` | ignored, `label_id` is still validated (`:49-55`) | same (`:84-85`) | Same. macOS baseline says a missing title is not the empty string |
| Event ids | rejects Cc, Cf (U+200B, U+FEFF, …) and whitespace (`:31`) | rejects only Cc and whitespace, so U+200B and U+FEFF get through (`:56`) | Swift (`history::json::identifier`) for `label_id`. `tool.call` `call_id` follows the original, which decodes it as any `String` and echoes it (macOS baseline ): empty, padded, format-character and long ids all get the failed reply. A missing or non-string `call_id` fails the original's event decode and ends the session, so the core answers `invalidIdentifier` there (macOS baseline `tool.call` row; `tool-calls.json`, `application/failure.json`) |
| Event without `type` | ignored (`:35`) | throws (`:70`) | Ignored |
| `session.created` without `session` | ignored (`:38`) | throws (`:73`) | Ignored |
| `window_index` | any non-boolean integer ≥ 0 up to `Int.max`, including exact floats such as `2.0` (`:39-40`) | integers only, up to `int.MaxValue` (`:73`) | Swift |
| Frame token totals | read from `telemetry.frame` and `session.closed` (`:9-12,58`) | same (`:65,91`) | Not read, and closing does not wait for them. The original (build 1002610) reads only `frame_id` and `input_video_capture_ntp_ms` from `telemetry.frame` and only `reason` from `session.closed` (帧遥测, reference). `telemetry.frame` still confirms a frame, see `INSPECTION-DIVERGENCES.md` |
| Repeated `tool.call` ids and limit | 1024 distinct ids; a repeat gets no reply, the 1025th throws (`:46`) | same, checked after insert (`:79`) | Original: every `tool.call` gets the failed reply, repeats included, with no limit, since `SkydiveAppSession` () keeps no `call_id` (macOS baseline `tool.result.submit` row, ). Fixtures `tool-calls.json`, `tool-calls-unbounded.json` |

## Offer

| Topic | macOS | Windows | Core |
|---|---|---|---|
| Builder | `SkydiveRealtimeSignal.Offer` (`SkydiveRealtime.swift:28-108`) | `RealtimeSessionInfo.Offer` (`RealtimeSessionInfo.cs:14-52`) | One `offer` op; the host passes `platform` and its options |
| Keyboard | `f1`–`f20`, `help` and `symbolic_hotkeys` `space_left`/`space_right` (`:36-39`; realtime-sd.md:55) | `keys: []` (`:21`) | Both platforms declare the Mac keys and Spaces hotkeys; Windows presses each one's equivalent from the core keymap (`core/KEYMAP.md`: `help` is Insert, `space_left`/`space_right` are Win+Ctrl+Left/Right) |
| Synthetic runs | `--test-pattern` sends the full offer (traces/official-pattern-1 meta) | `--realtime --pattern` sends no extensions, inspect, previews or drawing, and cannot resume (`:20,25,39`) | Option `minimal`, used only by the Windows pattern run, which cannot serve those features |
| Reasoning, ink, telemetry | settable; `frame_telemetry` only with `--latency-metrics` | fixed `medium`, ink on, no telemetry | Reasoning and ink are options with the Swift defaults. `frame_telemetry` is sent whenever `inspect` is, as in the original (1002610 对照) |
| Session overrides | arbitrary fields merged before resume (`:79-96`) | not supported | Neither client accepts arbitrary overrides. Only the declared SD options and the native platform enter the offer. |
| Resume merge | keeps fields already in `session` (`:103`) | overwrites (`:42-43`) | Only the history core supplies `history` and `state_checkpoint`. Nonempty resume data must contain exactly those two objects; minimal offers reject it. |

## Official endpoint and ChatGPT session (Windows, 2026-12-16)

Lines below are from the previous implementation unless marked as this branch.

| Topic | macOS | Windows before | Now |
|---|---|---|---|
| Offer `platform` and User-Agent on the official endpoint | `macos`, `Skydive/1.0 (macOS) SkydiveEvents/1` (`SkydiveRealtime.swift:72`; the original's value, realtime-sd.md:61, macOS baseline ) | official endpoint refused before signaling (`Realtime.cs:167`, `windows.officialUnavailable`) | User decision (2026-12-16): Windows sends `platform: "macos"` and the macOS User-Agent to the official endpoint only (`Realtime.cs` `Signal`, this branch), so the model sees `computer.platform=macos`. Any other `SKYDIVE_SIGNAL` still gets `windows` and `Skydive/1.0 (Windows) SkydiveEvents/1`. |
| What `platform=macos` means for keys | the model names keys the Mac way | the same keys were declared under `windows` | Nothing changes on the wire: `Platform::keyboard` declares the same `f1`–`f20`, `help` and `space_left`/`space_right` for both platforms (`session_info.rs`, `offer.json`). The keymap does not read the offer: Windows asks it with `platform: "windows"` (`Windows/CommandCore.cs:310`), so ⌘ chords, `help` and the Spaces hotkeys become their Windows equivalents (core/KEYMAP.md). The model has no reason to name `win` or `f21`–`f24`, which only Windows accepts; a Mac Ctrl chord (`ctrl+a` as line start) stays Ctrl on Windows, as the generic rule in KEYMAP.md already says. |
| Where the session comes from | Fixed ChatGPT.app helper | Standalone CLI or desktop helper | Both verify the Codex or ChatGPT desktop installation and use its bundled helper. `CODEX_CLI_PATH` can only select a verified candidate. Without a parent launcher, the native clients discover desktop installations. Neither client reads a credential file. |
| Account ID | decoded in Swift from the JWT payload (`ChatGPTSession.swift:75-84`; `-`/`_` swapped to the standard alphabet, so both alphabets were accepted) | none | Core `login` and the compatibility `account` op share `session_info::account_id` (`tests/fixtures/session/account.json`). It accepts base64url with or without padding (RFC 7515 section 2) and treats an empty claim as missing, so no empty `ChatGPT-Account-ID` header is sent. |
| Setup account step | Official endpoint only | Skipped | Both clients check the account during setup and again at session start. Custom endpoints skip the step even on restore. Core `login` distinguishes ChatGPT, API key and signed-out states and reuses `account_id` (`tests/fixtures/session/login.json`, `tests/fixtures/ui/setup.json`). |
| HTTP errors | `/realtime/sd HTTP {status} · {code} · {message}`, `unknown_error` and `notice.signalFailed` when the body has none, message cut to 400 graphemes; no redirects or cookies, 25 s (`SkydiveRealtime.swift:66-98`) | `EnsureSuccessStatusCode` (`Realtime.cs:459-460`) | Same text and limits on Windows; the request and its headers never enter an error. Answers without a session ID, `webrtc` transport or `v=0` SDP fail with `notice.invalidAnswer` on both. |
| History owner on the official endpoint | the token's account (`OpenSkydiveApp.swift:330-334`, `drafts.updateAccount`; history opened after the login is read, `openHistory`) | `SKYDIVE_ACCOUNT_ID` | Windows reopens history (`OpenHistory`) with the account ID returned by core `login`, as on macOS. A checkpoint from the last window resumes only for the account it was made for, else the session stops with `notice.resumeInvalid` (macOS `checkHistory`). Recent prompts of another (or no) account are dropped first (`drafts.updateAccount`). If `SKYDIVE_ACCOUNT_ID` is set and differs from the token's account, the session does not start (`notice.draftInvalid`), so history and checkpoints never go to another account. Other gateways keep `SKYDIVE_ACCOUNT_ID` as owner, opened in the window's constructor. |

## NACK

| Topic | macOS | Windows | Core |
|---|---|---|---|
| What is tracked | each physical pointer, keyboard and button/scroll input, with a quiet period, per activity; lines are sent before the next submitted frame (`RealtimeNack.swift:58-109`) | the same `pointer`/`keyboard`/`all` categories via shared `RealtimeNack`; sent before the next submitted frame (`Realtime.cs`, `RealtimeNack.cs`) | Shared Rust tracker formats and closes the input boundaries |
| Time base | `CMTime` relative to `RealtimeInspection.origin`, rounded half away from zero to µs | `Stopwatch` converted to integer nanoseconds relative to the capture origin | Integer ns relative to the capture origin; the core rounds half away from zero |
| `held_modifiers` | Mac key codes mapped to names in Swift (`:40-56`) | names from `NativeCommands.HeldModifiers` | Host passes names; the key-code tables stay native |
| Failed send | lines are not marked as sent and repeat on the next frame (`:92-95`) | same; the tracker marks boundaries sent only after a successful send | Host calls `sent` only after a successful send |

Physical takeover behavior is shared through `skydive_application_control`
on the Rust application handle. Both hosts
interrupt the current command batch, skip stale queued actions, release held
input, clear inspection/pointer state, and keep video flowing so the pending
NACK is sent before the next frame. Input capture and operating-system actions
remain host-specific. Windows counts `WM_INPUT` with a device handle (physical
input; the model's `SendInput` has none). Releases still reach the core while
editing; the editor blocks frame and microphone submission. macOS counts
every event without `RealtimeInput.marker`, so trackpad motion (`pointer`),
clicks, taps and two-finger scrolls (`.scrollWheel`, `all`) count. A Windows
precision touchpad's scrolls and taps reach apps without a device handle, like
`SendInput`, so Windows counts its HID digitizer reports instead
(`Windows/RawInput.cs`), and only when something changes, as a trackpad sends
macOS events only then: a finger moving half a millimetre (1/200 of the pad's
X range) is `pointer`; two or more fingers moving, a finger added or lifted
while another touches, the lift that ends a multi-finger scroll, the pad's
button going down or up, or a tap (a still finger lifting within 300 ms) are
`all`. Fingers resting still, a touch-down and palms (no Confidence) do not
count. What remains different: two-finger pinch and rotate and three- or
four-finger swipes count on Windows (`all`), since HID reports cannot tell them
from a two-finger scroll, while macOS does not monitor gesture events.
Both default to zero quiet time. macOS also reads the native preference
`skydive.<category>QuietPeriodMilliseconds`. See the macOS baseline
for the original timing and `APPLICATION.md` for the control ABI.
