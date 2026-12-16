# Inspection fixtures

Language-neutral replays of inspection sizing (`src/inspection/geometry.rs`), capture time,
frame/screen mapping and the inspection state machine (`src/inspection/state.rs`). The format is
the commands fixture format (`../commands/README.md`): `{"name", "source", "steps"}`, a step is
`{"on"?, "request", "expect"?, "repeat"?, "each"?}`, `expect` matches by subset and numbers by
value. Requests are sent to `skydive_inspection_call` (ops in `src/inspection/api.rs`).

The stateless op `fixtureTranscript` runs a fixture and returns every call as
`[{session, request, response}]`; hosts replay it through their own JSON codec on fresh handles
and require identical responses: `cargo test` (`tests/inspection_fixtures.rs`), Swift
(`OpenSkydive --inspection-probe`) and C# (`Tests/WindowsInspection`).

- `sizes.json`: the size tables of the Swift probe and of Tests/WindowsInspection (points equal
  to pixels at 96 dpi), the strip sizes of `probeDisplays`, and invalid inputs. The fits come
  from `geometry::fit`, `geometry::stream_size` and `geometry::detail_size`, and every host must
  get them bit for bit.
- `time.json`: NTP fixed point and milliseconds, RTP to capture stamp, and which service events
  name a capture.
- `mapping.json`: video pixel to screen point (`Desktop.position`), screen point to video pixel
  (`Desktop.pixel(at:)`) and the detail-to-video pixel map.
- `detail.json`: the stateful sequence of the Swift probe. `now` is the host clock in seconds.

Host-only checks stay in the hosts: CVPixelBuffer and CGImage rendering, multi-display tile
composition and thumbnail hit tests (macOS), and the encoder pipe, IDR and refresh logic (Windows).
