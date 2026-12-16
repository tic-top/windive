# Pointer motion fixtures

`motion.json` holds rows for the plain C functions of `src/ffi_motion.rs`. The
Rust core (`tests/motion_fixtures.rs`), Swift (`OpenSkydive --action-probe` and
`--mac-probe`, `RealtimeInputProbe.replayMotionFixtures`) and .NET
(`Tests/WindowsPointer`) call the same functions with the same inputs and must
get the same bits.

Every double is written as its IEEE-754 bit pattern, `"0x…"` (16 hex digits),
so no JSON codec rounds it. Integers (nanoseconds, deltas, presets, result
codes) are plain JSON numbers.

- `presets`: `{"name", "preset"}`, `skydive_motion_preset(name)`; `name` null
  is a NULL pointer.
- `durations`: `{"distance", "rate", "ordinary", "local", "ns"}`,
  `skydive_motion_duration_ns`; 0 means invalid.
- `ease`: `{"progress", "easing", "value"}`, `skydive_motion_ease`; easing 0 is
  the exponential curve, 1 smoothstep.
- `plans`: `{"label", "start", "target", "pointsPerUnit", "preset", "speed",
  "holding", "local", "result"}` for `skydive_motion_plan` (`speed` null means
  `has_speed = false`). When `result` is 0 the row adds `durationNs`, `easing`
  and `steps`. Replay each step in order: `skydive_motion_wake(motion, previous)`
  must equal `wakeNs` (`previous` is the prior step's `elapsedNs`, 0 at first),
  then `skydive_motion_step(motion, elapsedNs)` must give `x`, `y`, `deltaX`,
  `deltaY` and `done`. Elapsed times include late wakeups, a stall and a wake
  past the deadline.

On Apple platforms every double must match bit for bit: the rows are generated
there, with the libm the Swift client calls. On Windows x64 Rust's `exp` and
`log1p` come from the MSVC UCRT, which differs from Apple's in the last bits
(on a Windows test machine 5 of the 1,236 steps, positions off by 2 ULP, about 2e-13 points), so
`tests/motion_fixtures.rs` and `Tests/WindowsPointer` each accept, off macOS,

    |found − expected| ≤ 16 × ulp(scale)

where `scale` is `max(|start.x|, |start.y|, |target.x|, |target.y|, 1)` for
step positions and `max(|expected|, 1)` for doubles outside a move (easing
values), and `ulp(s)` is the gap from `s` to the next larger double. ULP of the
value itself would blow up near 0, where a path crossing an axis turns 2e-13
points into thousands of ULP. Both print `N rows off by up to K ULP of the move
scale (limit 16)`, so drift growth stays visible. Nanoseconds, deltas, wakes and flags stay exact everywhere. The
Swift replay always runs on macOS and is exact.

The rows are generated from `src/motion.rs`
(`cargo test --test motion_fixtures -- --ignored regenerate`), not written by
hand, and replayed on all three hosts: the Rust tests, the Swift probes and
`Tests/WindowsPointer`. A change to `src/motion.rs` that moves any bit shows up
as a diff of this file when it is regenerated. Plan rows with `pointsPerUnit`
≠ 1 are the Windows DPI rows. No row produces a NaN, whose bits differ between
arm64 and x64.
