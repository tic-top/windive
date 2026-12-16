# skydive-core

Platform-neutral logic shared by the macOS (Swift) and Windows (C#) clients.
The platform layers keep capture, encoding, input injection, audio and UI;
everything that is plain computation over values lives here, once.

| Called | Interface | Why |
|---|---|---|
| Every frame (cadence, SEI prefix, batch/freshness checks) | Plain C ABI, `include/SkydiveCore.h`, `src/ffi.rs` | Pointers in, no allocation, no copies |
| Per event (application, history, session info, offer, NACK) | One JSON request per call: `skydive_application_call` or the relevant domain API; reply freed with `skydive_string_free` | Less hand-written glue |

## 行为基准

以 macOS 客户端为准；两端都通过 core 得到相同的行为。`*-DIVERGENCES.md` 记录两端原先的差别和每一处取舍。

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
  Swift `RealtimeHistory.swift` and C# `Windows/RealtimeHistory.cs` are thin
  wrappers over it. How the old C# client differed: `HISTORY-DIVERGENCES.md`.
- `session_info`, `nack`, `session_api`, `ffi_session`: session-level events
  (`tool.call`, `computer.label.updated`, `telemetry.frame`, `session.*`), the
  `POST /realtime/sd` offer, and the `computer.input.nack` tracker. Swift
  `RealtimeSessionInfo.swift` / `RealtimeNack.swift` and C#
  `Windows/RealtimeSessionInfo.cs` / `Windows/RealtimeNack.cs` are thin wrappers
  with the same type and method names. Differences: `SESSION-DIVERGENCES.md`.
- `motion`, `ffi_motion`: the pointer motion plan: speed presets, log timing, 8 ms steps, easing and
  integer deltas, as caller-owned C structs (`skydive_motion_plan`,
  `skydive_motion_step`, `skydive_motion_wake`). Swift `RealtimeInput.move` and
  C# `RealtimePointer.ApplyAsync` only sleep and post. Differences:
  `MOTION-DIVERGENCES.md`.
- `inspection`, `ffi_inspection`: ordinary and detail picture sizes, NTP capture time,
  video-pixel/screen mapping, and the `computer.inspect` state machine (picture
  registry, one pending request, exact acknowledgement, 3 s deadline, detail to
  video remapping). Plain C for the math, a JSON handle for the state. Swift
  `RealtimeInspection.swift` / `Desktop.position` and C#
  `Windows/RealtimeInspection.cs` / `CommandCore.ScreenPixel` call it.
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
  and C# `Windows/DisplayCore.cs` call the same functions; the Windows GPU
  helper calls them from C++. Plain C per frame and per command, plus the JSON
  handle `skydive_display_call` (`src/display/api.rs`) for the fixtures.
  Rect, Size and the pixel map are `inspection::geometry`'s; Swift's min/max
  live once in `swift_math`. Fixtures: `tests/fixtures/display`. Differences:
  `DISPLAY-DIVERGENCES.md`.

- `ui`, `ffi_ui`: the user-facing flow and copy of both clients: one string
  catalog (the macOS texts: English interface, Chinese client errors), the first-run setup
  steps per platform, the composer's controls per session state and its menu,
  the settings with launch defaults and change effects, the Esc-twice stop rule, and the
  notices for `session.closed` and command failures. A JSON handle holds the setup;
  everything else is stateless. Swift `UICore.swift` and C#
  `Windows/UICore.cs` wrap it; windows and layout stay native. Fixtures:
  `tests/fixtures/ui`. Differences: `UI-DIVERGENCES.md`.

## Checks


```bash
cargo test --features c-reference
```

`c-reference` compiles the earlier C core (`tests/reference`, symbols renamed
to `ref_*`) and compares the Rust port bit for bit on edge cases and random
inputs. It also compiles `tests/abi/abi_check.c` against the shipped header and
links it to the Rust exports, so a header that drifts from `ffi.rs` fails.

`tests/history_fixtures.rs` replays `tests/fixtures/history/*.json`, the
language-neutral form of the Swift history probes (format in that folder's
README) through the C ABI. The op `fixtureTranscript` returns every call a
fixture makes; `OpenSkydive --history-probe` (Swift) and `Tests/WindowsHistory`
(.NET) replay those calls through their own JSON codec and must get the same
replies.

`tests/session_fixtures.rs` replays `tests/fixtures/session` and
`tests/fixtures/nack` (format in `tests/fixtures/session/README.md`) and the
older `Tests/SessionEvents.json` through the C ABI; `OpenSkydive --mac-probe`
and `Tests/WindowsSession` replay the same files.

From the repository root, `npm ci --prefix replay --ignore-scripts` then
`node scripts/sd-probe.mjs` exercises signaling, synthetic H.264 video, commands and
receipts against a local SD gateway. Model adaptation belongs on the server.

`tests/motion_fixtures.rs`, `OpenSkydive --action-probe` / `--mac-probe` and
`Tests/WindowsPointer` replay every row of `tests/fixtures/motion` through the C ABI.

`bash scripts/equivalence-check.sh` runs both input adapters in dry-run mode on the
seeded command lists in `tests/fixtures/equivalence` and compares their traces
(`node scripts/architecture-check.mjs` checks the client entry points).

Measured on Apple silicon, release build called from C through the C ABI:
cadence ≈ 1.1 ns/call (C ≈ 1.2), SEI prefix ≈ 13 ns/call (C ≈ 14).

## Build outputs

- macOS: `core/build-apple.sh` (run by `build.sh`) writes the universal
  `build/apple/libSkydiveCore.a`; `Package.swift` links it as the `SkydiveCore` module.
- Windows: `Windows/BuildGpuVideo.cmd` runs cargo for `x86_64-pc-windows-msvc`;
  `NativeVideo*.exe` link `SkydiveCore.dll.lib` and the app loads `SkydiveCore.dll`
  through `SessionCore.cs` (`DllImport("SkydiveCore")`).
- .NET tests: `Tests/SessionCore.targets` builds the host library and copies it
  next to the test binary.
