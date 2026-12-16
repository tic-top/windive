# Pointer motion: where the clients differ from the original

The core (`src/motion.rs`, `src/ffi_motion.rs`) computes the plan for both clients. Before this batch neither client animated
`computer.move`: both jumped to the target in one event. The lines below are the
places where a client still differs from the original, and why.

| Topic | Original | macOS | Windows | Why |
|---|---|---|---|---|
| Plan, easing, step interval | log timing at 600 points, 8 ms steps, exponential easing for local targets | core | core | Same |
| Distance unit | desktop points (`hypot` at reference) | points | pixels × 96 / DPI of the monitor under the start point (`WindowsHost.PointsPerPixel`) | Windows has no point space; 96 dpi is Windows' 100 % scale, matching a 1x Mac display |
| What moves during a plain move | the system cursor, with `mouseMoved` events | same | only the model arrow; the system cursor moves on each step only while a button is held | Windows already keeps the user's cursor for non-drag moves; clicks still land on the final model position |
| Local or remote target (`w25`) | depends on `self+0x30`, `self+0xd0` and flag `[0x406]`, not decoded | always local | always local | Both clients only drive the local desktop |
| Progress ratio | `Duration / Duration` on 128-bit attoseconds | nanoseconds as `f64` | same | Durations are whole nanoseconds (`ceil` at reference), so the ratio can differ only in the last bit |
| Sleep | `Clock.sleep(until:tolerance:)`, zero tolerance under 2.5 ms | same, `ContinuousClock` | high-resolution waitable timer (`CREATE_WAITABLE_TIMER_HIGH_RESOLUTION`), `Thread.Sleep` fallback | No tolerance API on Windows; a late wakeup only drops steps, never the end point |
| Click state on motion events | field 1 set to 1 | unchanged: 0 for moves, the press count while dragging | SendInput has no click state | Kept the drag click count so a double-click drag stays one gesture; unverified which the original's drag uses |
| Preset source | setting `cursorSpeed` read at session start, default balanced | `UserDefaults` key `skydive.cursorSpeed` | environment `SKYDIVE_CURSOR_SPEED` | Neither client has a settings screen for it yet; both take `deliberate`, `balanced` or `fast` through `skydive_motion_preset` |
| Explicit `SPEED` | only from the text command language; JSON moves carry no speed (key table reference) | not passed (JSON has none) | same | The realtime protocol has no field for it |
| Floating point on Windows | Apple libm `exp`, `log1p`, `hypot` | same libm, bit for bit with the original (`core/tests/fixtures/motion`) | Rust calls the MSVC UCRT `exp`/`log1p`, which differ in the last bits: 5 of the 1,236 fixture steps have positions 2 ULP (≈2e-13 pt) apart; deltas, wakes and durations identical | A portable libm (the `libm` crate) differs from Apple's on 10 % of `exp` inputs, and Apple's own `exp` is not correctly rounded (329 of 200,000 samples), so no implementation matches the original on both platforms. Windows rounds positions to whole pixels, so the difference cannot show; fixture replays off macOS allow 16 ULP of the move scale (formula in `tests/fixtures/motion/README.md`) and print the rows off and the largest distance |
