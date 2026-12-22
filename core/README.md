# skydive-core

Platform-neutral logic shared by the macOS (Swift) and Windows (C#) clients.
The platform layers keep capture, encoding, input injection, audio and UI;
everything that is plain computation over values lives here, once.

| Called | Interface | Why |
|---|---|---|
| Every frame (cadence, SEI prefix, batch/freshness checks) | Plain C ABI, `include/SkydiveCore.h`, `src/ffi.rs` | Pointers in, no allocation, no copies |
| Per event (application, history, session info, offer, NACK) | One JSON request per call: `skydive_application_call` or the relevant domain API; reply freed with `skydive_string_free` | Less hand-written glue |

## 行为基准

两端通过共享核心和相同的测试夹具对齐行为。平台差异见 `*-DIVERGENCES.md`。

## Modules

- `application`, `ffi_application`: the live session's SD event routing, lifecycle,
  command policy and ordered effects. Owns `SessionInfo`, `commands::Session`
  and `history::History`. See [contract and transitions](APPLICATION.md) and
  [platform differences and interop](APPLICATION-DIVERGENCES.md).
- `cadence`, `frame`, `session`, `ffi`: per-frame checks behind the C ABI.
- `history`: the session history and memory state machine ported from Swift
  `RealtimeHistory` (task roster, checkpoints and continuations, history pages,
  attachment transfers, drafts). JSON events in, JSON replies out, clock passed
  in. `history::api` is the request protocol behind `skydive_history_call`;
  Swift `RealtimeHistory.swift` and C# `clients/windows/Session/RealtimeHistory.cs` are thin
  wrappers over it. How the old C# client differed: `HISTORY-DIVERGENCES.md`.
- `session_info`, `nack`, `session_api`, `ffi_session`: session-level events
  (`session.created`, `tool.call`, `computer.label.updated`), the
  `POST /realtime/sd` offer, and the `computer.input.nack` tracker. Swift
  `RealtimeSessionInfo.swift` / `RealtimeNack.swift` and C#
  `clients/windows/Session/RealtimeSessionInfo.cs` / `clients/windows/Input/RealtimeNack.cs` are thin wrappers
  with the same type and method names. Differences: `SESSION-DIVERGENCES.md`.
- `motion`, `ffi_motion`: the shared pointer motion plan: speed presets, log timing, 8 ms steps, easing and
  integer deltas, as caller-owned C structs (`skydive_motion_plan`,
  `skydive_motion_step`, `skydive_motion_wake`). Swift `RealtimeInput.move` and
  C# `RealtimePointer.ApplyAsync` only sleep and post. Differences:
  `MOTION-DIVERGENCES.md`.
- `composer_motion`, `ffi_composer_motion`: the submit motion, fold spring, button
  highlight, orb turn and title shimmer of the composer, as plain
  functions returned by value (`skydive_composer_*`). Fixtures: `tests/fixtures/composer_motion`.
  Differences: `COMPOSER-MOTION-DIVERGENCES.md`.
- `inspection`, `ffi_inspection`: ordinary and detail picture sizes, NTP capture time,
  video-pixel/screen mapping, and the `computer.inspect` state machine (picture
  registry, one pending request, exact acknowledgement, 3 s deadline, detail to
  video remapping). Plain C for the math, a JSON handle for the state. Swift
  `RealtimeInspection.swift` / `Desktop.position` and C#
  `clients/windows/Capture/RealtimeInspection.cs` / `CommandCore.ScreenPixel` call it.
  Fixtures: `tests/fixtures/inspection`. Differences: `INSPECTION-DIVERGENCES.md`.
- `annotations`, `ffi_annotations`: validation of `computer.label`, `.box`,
  `.fill`, `.rect`, `.platter`, `.line`, `.circle`, `.arc` and `.polyline` and
  their neutral marks (shape, screen-local geometry, colours, width, label);
  per session handle (`board.rs`, `ink.rs`) `computer.ink` pens and playback
  timing, marker, eraser, selection copy/cut/paste, desktop expiry and the
  canvas registry (32 listed, 64 active, 64 retained in 128 MiB, 256 canvas
  and 64 desktop marks). Replies carry ordered effects; macOS builds CGPaths,
  Windows GDI+ paths, and each keeps windows, timers and copied pixels.
  Fixtures: `tests/fixtures/annotations`. Differences: `ANNOTATIONS-DIVERGENCES.md`.

- `display`, `ffi_display`: the multi-display layout (strip side, slots,
  thumbnails), hit testing and inspect-to-video thumbnail remapping, thumbnail
  preview routing, the SVIEW payload and the composited cursor rectangle,
  ported from Swift `MultiDisplayLayout` / `DisplayPointer` /
  `RealtimeCursorCompositor`. Frame sizes with the strip reserved and the
  inspect strip split are in `inspection` (`skydive_video_size`, `target`). Swift
  and C# `clients/windows/Core/DisplayCore.cs` call the same functions; the Windows GPU
  helper calls them from C++. Plain C per frame and per command, plus the JSON
  handle `skydive_display_call` (`src/display/api.rs`) for the fixtures.
  Rect, Size and the pixel map are `inspection::geometry`'s; Swift's min/max
  live once in `swift_math`. Fixtures: `tests/fixtures/display`. Differences:
  `DISPLAY-DIVERGENCES.md`.

- `diagnostics`, `ffi_diagnostics`: the per-session ring of key records behind
  the Send diagnostics button, which session ends count as abnormal, the
  allowlist and redaction of the report (`schema: 1`, at most 256 KiB, oldest
  records dropped first), the single upload endpoint and the reading of its
  reply. Swift and C# `SessionDiagnostics` wrap it; device facts and HTTPS stay
  native. Fixtures: `tests/fixtures/diagnostics`. User-facing summary:
  `../docs/diagnostics-report.md`.

- `ui`, `ffi_ui`: the user-facing flow and copy of both clients: one string
  catalog (the macOS texts: English interface, Chinese client errors), the first-run setup
  steps per platform, the composer's controls per session state and its menu,
  the settings with launch defaults and change effects, the Esc-twice stop rule, and the
  notices for `session.closed` and command failures. A JSON handle holds the setup;
  everything else is stateless. Swift `UICore.swift` and C#
  `clients/windows/Core/UICore.cs` wrap it; windows and layout stay native. Fixtures:
  `tests/fixtures/ui`. Differences:
  `UI-DIVERGENCES.md`.

## Checks


```bash
cargo test --features c-reference
```

`c-reference` compiles the original C core (`tests/reference`, symbols renamed
to `ref_*`) and compares the Rust port bit for bit on edge cases and random
inputs. It also compiles `tests/abi/abi_check.c` against the shipped header and
links it to the Rust exports, so a header that drifts from `ffi.rs` fails.

`tests/history_fixtures.rs` replays `tests/fixtures/history/*.json`, the
language-neutral form of the Swift history probes (format in that folder's
README) through the C ABI. The op `fixtureTranscript` returns every call a
fixture makes; `OpenSkydive --history-probe` (Swift) and `tests/WindowsHistory`
(.NET) replay those calls through their own JSON codec and must get the same
replies.

`tests/session_fixtures.rs` replays `tests/fixtures/session` and
`tests/fixtures/nack` (format in `tests/fixtures/session/README.md`) and the
older `tests/SessionEvents.json` through the C ABI; `OpenSkydive --mac-probe`
and `tests/WindowsSession` replay the same files.

From the repository root, `npm ci --prefix tests/replay --ignore-scripts` then
`node tools/sd-probe.mjs` exercises signaling, synthetic H.264 video, commands and
receipts against a local SD gateway. Model adaptation belongs on the server.

`tests/motion_fixtures.rs`, `OpenSkydive --action-probe` / `--mac-probe` and
`tests/WindowsPointer` replay those rows through the C ABI.

Measured on Apple silicon, release build called from C through the C ABI:
cadence ≈ 1.1 ns/call (C ≈ 1.2), SEI prefix ≈ 13 ns/call (C ≈ 14).

## Build outputs

- macOS: `core/build-apple.sh` (run by `build.sh`) writes the universal
  `build/apple/libSkydiveCore.a`; `Package.swift` links it as the `SkydiveCore` module.
- Windows: `clients/windows/BuildGpuVideo.cmd` runs cargo for `x86_64-pc-windows-msvc`;
  `NativeVideo*.exe` link `SkydiveCore.dll.lib` and the app loads `SkydiveCore.dll`
  through `SessionCore.cs` (`DllImport("SkydiveCore")`).
- .NET tests: `tests/SessionCore.targets` builds the host library and copies it
  next to the test binary.
