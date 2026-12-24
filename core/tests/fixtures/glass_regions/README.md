# Glass region fixtures

`glass_regions.json` holds rows for the plain C functions of `src/ffi_glass_regions.rs`.
The Rust core (`tests/glass_regions_fixtures.rs`), Swift (`OpenSkydive --mac-probe`,
`GlassRegionsProbe`) and .NET (`tests/WindowsUI`) replay them. Distances are in points and the
y axis points down.

- `hits`: `regions` are drawn in order, the header first. A region is its `frame` with corners of
  `radius`, or a closed `contour` drawn in `size` and stretched to the frame. Each point is
  `x, y, region, close`: the last region that holds it, or -1 when the click passes through
  , and whether it is on the 26 point square of the × on the corner of the header
  . The expected values come from a separate Python check of corners and angles.
- `hover`: the × appears when the pointer is on the header and leaves when it is more than 20 points
  away .
- `press`: how far the pointer has moved since the press. The button stays pressed within 3 points
  , on the orb only sideways movement counts, and 3 points sideways move the panel
  .
