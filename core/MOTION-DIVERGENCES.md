# Pointer motion: where the clients differ

The core (`src/motion.rs`, `src/ffi_motion.rs`) computes one motion plan for both
clients: speed presets, log timing at 600 points, 8 ms steps, exponential easing
and integer deltas. Before the core, neither client animated `computer.move`:
both jumped to the target in one event. The lines below are the places where
the two clients still differ, and why.

| Topic | macOS | Windows | Why |
|---|---|---|---|
| Distance unit | desktop points | pixels × 96 / DPI of the monitor under the start point (`WindowsHost.PointsPerPixel`) | Windows has no point space; 96 dpi is Windows' 100 % scale, matching a 1x Mac display |
| What moves during a plain move | the system cursor, with `mouseMoved` events | only the model arrow; the system cursor moves on each step only while a button is held | Windows keeps the user's cursor for non-drag moves; clicks still land on the final model position |
| Local or remote target | always local | always local | Both clients only drive the local desktop |
| Sleep | `Clock.sleep(until:tolerance:)` on `ContinuousClock`, zero tolerance under 2.5 ms | high-resolution waitable timer (`CREATE_WAITABLE_TIMER_HIGH_RESOLUTION`), `Thread.Sleep` fallback | No tolerance API on Windows; a late wakeup only drops steps, never the end point |
| Click state on motion events | 0 for moves, the press count while dragging | SendInput has no click state | The drag keeps its click count so a double-click drag stays one gesture |
| Preset source | `UserDefaults` key `skydive.cursorSpeed` | environment `SKYDIVE_CURSOR_SPEED` | Neither client has a settings screen for it yet; both take `deliberate`, `balanced` (default) or `fast` through `skydive_motion_preset` |
| Explicit speed | not passed | same | JSON moves carry no speed field |
| Floating point | Apple libm `exp`, `log1p`, `hypot` | Rust calls the MSVC UCRT `exp`/`log1p`, which differ in the last bits: 5 of the 1,236 fixture steps have positions 2 ULP (≈2e-13 pt) apart; deltas, wakes and durations identical | No libm gives the same bits on both platforms (the `libm` crate differs from Apple's on 10 % of `exp` inputs). Windows rounds positions to whole pixels, so the difference cannot show; fixture replays off macOS allow 16 ULP of the move scale (formula in `tests/fixtures/motion/README.md`) and print the rows off and the largest distance |
