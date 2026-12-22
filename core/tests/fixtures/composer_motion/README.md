# Composer motion fixtures

`composer_motion.json` holds rows for the plain C functions of
`src/ffi_composer_motion.rs`. The Rust core (`tests/composer_motion_fixtures.rs`),
Swift (`OpenSkydive --mac-probe`, `ComposerMotionProbe`) and .NET
(`tests/WindowsUI`) call the same functions with the same inputs.

Every double is its IEEE-754 bit pattern, `"0x…"` (16 hex digits). Times are in
seconds, distances in points.

- `submitDuration`: `skydive_composer_submit_duration()`.
- `submit`: `elapsed` gives `pressScale`, `pillScale`, `pillShift`, `settled`.
- `springs`: `to` gives `response`, `dampingFraction`, `blendDuration`.
- `folds`: `from`, `to`, `velocity`, `elapsed` give `progress`, `speed` (the
  velocity at `elapsed`) and `settled`.
- `widths`: `progress`, `fieldWidth`, `diameter` give `width`.
- `drops`: `progress`, `diameter`, `orb` give `drop`.
- `highlightTargets`: `enabled`, `hovered`, `pressed`, `reduceMotion` give `to`
  and `duration`.
- `highlightOpacities`: `from`, `to`, `duration`, `elapsed` give `opacity`.
- `orbTurns`: `from`, `turning`, `elapsed` give `angle` in radians and `settled`.
- `shimmers`: `time` gives `start` and `end`, in title widths, and `opacity`.

On Apple platforms every double must match bit for bit. Elsewhere `exp`, `sin`,
`cos` and `tanh` come from another libm, so a double may be off by
`16 × ulp(max(|expected|, 8))`. The floor of 8 covers the largest terms that
cancel inside a fold's velocity. Flags are exact everywhere.

The rows are generated from `src/composer_motion.rs`:
`cargo test --test composer_motion_fixtures -- --ignored regenerate`.
