# Inspection fixtures

Language-neutral replays of inspection sizing (`src/inspection/geometry.rs`), capture time,
frame/screen mapping and the inspection state machine (`src/inspection/state.rs`). The format is
the commands fixture format (`../commands/README.md`): `{"name", "source", "steps"}`, a step is
`{"on"?, "request", "expect"?, "repeat"?, "each"?}`, `expect` matches by subset and numbers by
value. Requests are sent to `skydive_inspection_call` (ops in `src/inspection/api.rs`).

The stateless op `fixtureTranscript` runs a fixture and returns every call as
`[{session, request, response}]`; hosts replay it through their own JSON codec on fresh handles
and require identical responses: `cargo test` (`tests/inspection_fixtures.rs`), Swift
(`OpenSkydive --inspection-probe`) and C# (`tests/WindowsInspection`).

- `sizes.json`: the size tables of the Swift probe and of tests/WindowsInspection (points equal
  to pixels at 96 dpi), the strip sizes of `probeDisplays`, and invalid inputs. Every host replays the same size tables.
- `scale.json`: `videoSize` with the chosen capture size (`scale`); an unknown or unavailable choice gives
  the ordinary size.
- `rate.json`: encoder target bitrate (`targetBitrate`) matching `ExternalScreenEncoder.targetBitrate`. Windows uses the same function
  at encoder setup with fps 60 and scale 1.
- `time.json`: NTP fixed point and milliseconds, RTP to capture stamp, and which service events
  name a capture.
- `mapping.json`: video pixel to screen point (`Desktop.position`), screen point to video pixel
  (`Desktop.pixel(at:)`) and the detail-to-video pixel map.
- `detail.json`: the stateful sequence of the Swift probe. `now` is the host clock in seconds.

Host-only checks stay in the hosts: CVPixelBuffer and CGImage rendering, multi-display tile
composition and thumbnail hit tests (macOS), and the encoder pipe, IDR and refresh logic (Windows).
