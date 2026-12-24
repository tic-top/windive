# Submit animation fixtures

`composer_submit.json` holds rows for the plain C functions of `src/ffi_submit.rs`. The
Rust core (`tests/composer_submit_fixtures.rs`), Swift (`OpenSkydive --mac-probe
composer-stage`) and .NET (`tests/WindowsUI`) call the same functions with the same
inputs.

Every double is its IEEE-754 bit pattern, `"0x…"` (16 hex digits). Pixels are plain hex,
four bytes each. Times are in seconds unless noted, distances in points.

- `durations`: `animation` gives the seconds after which nothing but the turn moves
  (`duration`) and the seconds the ink is drawn (`inkDuration`).
- `layouts`: the header, the text and the scale give the first line's `top` and the size of
  the image the text flows in, in pixels.
- `motions`: `animation` (0 pill, 1 blossom, 2 droplet) and `elapsed` give every field of
  `SkydiveSubmitMotion`. `inkTime` is in thousandths of 1.25 s, the clock of the original.
- `droplets`: `elapsed` gives every field of `SkydiveSubmitDroplet`.
- `outlines`: `elapsed` and `inset` give every seventh point of the header's edge
  (`header`) and of the free droplet (`droplet`), x before y, from the middle of the
  header's lower edge.
- `source`: a made-up image of 60 × 32 pixels.
- `inks`: `time`, `blur`, `widthScale` and `textRight` turn `source` into `pixels`. The
  text is 10 high at (4, 4), in a header 18 high, at scale 1.

A NaN `elapsed` means that nothing may move: the rest position.

On Apple platforms every value must match bit for bit. Elsewhere the libm differs, so a
double may be off by `64 × ulp(max(|expected|, 64))` and a pixel byte by 1. The points of
`outlines` have that tolerance everywhere, because an optimized build takes sine and cosine
in one call whose last bit can differ. Flags are exact everywhere.

The rows are generated from `src/submit`:
`cargo test --test composer_submit_fixtures -- --ignored regenerate`.
