# Display fixtures

Language-neutral replays of the multi-display layout, thumbnail hit test and remap, SVIEW, the
composited arrow rectangle and thumbnail routing (`src/display/mod.rs`). The format is the
commands fixture format (`../commands/README.md`): `{"name", "source", "steps"}`, a step is
`{"on"?, "request", "expect"?, "repeat"?, "each"?}`, `expect` matches by subset and numbers by
value. Requests are sent to `skydive_display_call` (ops in `src/display/api.rs`); a step with
`on` uses a handle, which holds the thumbnail preview for `route`.

The stateless op `fixtureTranscript` runs a fixture and returns every call as
`[{session, request, response}]`; hosts replay it through their own JSON codec on fresh handles
and require identical responses: `cargo test` (`tests/display_fixtures.rs`), Swift
(`OpenSkydive --mac-probe`, `MultiDisplayLayout.probeFixtures`) and C# (`tests/WindowsInspection`).

- `layout.json`: the offline vectors of macOS baseline (AB/A, AB/B, ABC/C, ABC/A compact),
  the Windows composed frame of tests/WindowsInspection (944×532 video, 1516×852 detail with a
  180 strip), the three layout errors, thumbnail hit tests and detail-to-video thumbnail remap.
- `view.json`: SVIEW v1 snapshots and the ten payload bytes, including a pointer off every
  display, an invalid view and the clamped `Int32` bounds.
- `tiles.json`: the red outline width of the pointer display's tile and the aspect fit of a thumbnail in its tile.
- `cursor.json`: arrow placement with hotspot, negative display origin, per-axis scale and both
  origins; a pointer outside the display gives no arrow.
- `route.json`: a session on the Windows frame: move onto a tile previews it (not while a button
  is held), a left click selects, leaving the tile needs an absolute move, a frame without tiles
  drops the preview.

Per-frame and per-command paths keep calling the plain C functions (`skydive_display_layout`,
`skydive_display_hit`, `skydive_display_remap`, `skydive_display_view_payload`,
`skydive_display_route`, `skydive_cursor_rect`); the JSON ops call the same Rust functions. Host-only
checks stay in the hosts: tile composition in CVPixelBuffer (macOS) and on the GPU (Windows),
the encoder pipe and SCK/WGC capture.
