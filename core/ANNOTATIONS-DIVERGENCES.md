# Annotations: what changed when both clients moved to the core

The core follows the original Mac Skydive. Where the original is
silent, it follows the Swift client (`RealtimeAnnotations.mark`, `.color`). Each line cites what it relies on.

| Topic | Before | Now (both clients) | Evidence |
|---|---|---|---|
| Shape and label validation | each client had its own copy of the rules | core `mark`; fixture `shapes.json` holds the Swift probe's vectors | Swift probe (`RealtimeAnnotations.probe`); original command shapes macOS baseline:8` |
| Rectangle corners | Windows rejected `from == to` first, then a non-positive size | `from < to` on both axes, as on macOS (same commands refused) | Swift `mark` |
| Shape colours | Windows read colours up to 32 bytes long | palette name or `#RRGGBB[AA]`, at most 16 bytes; label colour names up to 32 bytes, unknown ones black | Swift `color`, `mark` |
| Fill alpha | Windows capped at 77/255, macOS at 0.3 | 0.3 in the mark; Windows rounds to 77, so no visible change | Swift `mark` |
| Integers | Windows accepted any integral number in `int` range | integral numbers, including `3.0`, never booleans (NSNumber semantics), within `i64` | Swift `integer` |
| Mapping | both used `(p + 0.5) · scale` | the core applies it and returns screen-local points; GDI+ and CGPath only build the path | both hosts |

## Ink, selection and canvases (`board.rs`, `ink.rs`)

The core keeps pens, playback timing, the selection, desktop expiry and the canvas registry, and answers
each call with ordered effects. Hosts keep only what needs the platform: paths, pixels of copied ink,
windows, the display link or 16 ms timer, and the clock (`now` is passed in). Fixtures: `ink.json`,
`selection.json`, `canvases.json`.

| Topic | Before | Now (both clients) | Evidence |
|---|---|---|---|
| Pen state and timing | two copies (`Pen`/`InkMotion`, `InkPen`/`Ink`) | default speed 480, `speed` 1…10000 and kept per tool, scaled by the width ratio, duration `Σ hypot / speed`, strokes of one tool chained (start = max(now, previous end)) | macOS baseline, `:14`, `:15` |
| Desktop expiry | macOS: a sleep loop per panel; Windows: `Expire` before each draw and in the timer | a mark expires 6 s after its playback ends (shapes 6 s after drawing); `tick {now}` and every desktop draw remove expired marks; hosts wake at `expires` | macOS baseline |
| Unknown ink tool or gesture, `text1` with another gesture | Windows failed the command | not handled on the desktop, `unsupported` on a canvas (macOS) | Swift `apply` |
| A stroke of one repeated point | Windows drew a one-point path as a dot | an `ellipse` mark of the line width, filled (macOS); same pixels | Swift `mark` |
| Marker alpha | Windows 89/255, macOS 0.35 | 0.35; Windows rounds to 89, no visible change | Swift `mark` |
| Copy and cut | Windows kept a lazy snapshot, at most 4 levels deep, within 16 MiB of estimated mark bytes | copy rectangle = integral bounding box, non-empty, at most 2,097,152 px; no depth limit (macOS). The host still keeps the pixels: a CGImage on macOS, a lazy snapshot on Windows, under the core's copy key | Swift `select`, `snapshot` |
| Paste budget | Windows counted estimated snapshot bytes, macOS image bytes | 16 MiB of pasted copies at 4 bytes a pixel per surface | Swift `select` |
| Canvas placement | Windows had its own checks | Swift `Placement`: `canvas_id` 1…128 bytes without white space or control characters, `title` ≤ 512 bytes without control or newline characters (empty → id), integer `origin`/`size` inside the frame, display rectangle 1…8192 per side. Windows still refuses a display over 32768 px (GDI bitmap) before asking the core | Swift `Placement`, macOS baseline:8` |
| Same canvas, moved | Windows kept the window open and dropped the saved frame | effects `close`, then `show {moved: true}`: the window reopens at the new place (macOS `update`) | Swift `RealtimeCanvas.update` |
| Retained eviction | macOS by close instant, Windows by close counter | one counter (creation counts as a close), the oldest closed canvas first, else the last retained one | macOS baseline, Swift `trimRetained` |
| Retained byte estimate | macOS: layout stride + 64 per path element + image bytes; Windows: 256 + 8 per point + 2 per character | `256 + 16 · points + id and label bytes + pasted pixels · 4` on both | local policy, macOS baseline ("估算") |
| Desktop geometry change | Windows cleared at once when `DisplayOrigin` changed | the core clears when the frame or display rectangle of a desktop draw changes (macOS); Windows also sends `clearDesktop` when `DisplayOrigin` changes, as before | Swift `perform` |
| `canvas.list` over 32 | same on both | `tooManyCanvases`, the previous listing is dropped | macOS baseline |

Not reproduced (as before): the selection tool's own speed 1440 (macOS baseline, the lasso has no
playback here), smoothed curves and the original receipt timing. `counts` without
`now` counts desktop marks until `tick` removes them (macOS `renderedMarkCount`); Windows passes `now`.
