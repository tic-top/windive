# Inspection: what changed when both clients moved to the core

The core follows the original Mac Skydive. Where the original is silent, it follows
the Swift client. Each line below cites the evidence it relies on.

| Topic | Before | Now (both clients) | Evidence |
|---|---|---|---|
| Ordinary video size | Windows took 41% of the native pixels | 41% of the logical points (`native / scale`, `scale = dpi / 96` from `GetDpiForMonitor`); same as macOS. At 100% scaling nothing changes | macOS baseline; macOS baseline, `:75` |
| Detail size | Windows fitted 78% of the native pixels | 78% of the logical points, at most 2048 blocks. On a 150% display the detail picture is smaller than before (2560×1600 gives 1332×832 at 150% and 1600×1000 at 125%, not 1792×1120) | macOS baseline, `:78` |
| Picture registry and acknowledgement | Windows kept its own 1024-stamp queue and acknowledged in `Observe` | the core keeps both; a stamp acknowledges only if it equals the encoded detail picture and the latest capture, before the deadline | macOS baseline, `:85` |
| `ready` updates | Windows acknowledged on a `ready` update's arrival, macOS when the command runs (`geometry`) | both go through core `geometry`. Windows still calls it on arrival, because its command queue waits for the inspection; macOS reports the inspection result asynchronously and calls it at execution | macOS baseline, `:86` |
| Frame size of a stamped command on Windows | `TryGetFrameSize` refused the pending detail stamp | it is core `geometry`, so a command naming the encoded detail picture acknowledges it, as on macOS | macOS baseline |
| Which events name a capture | Windows read `input_video_capture_ntp_ms` with `TryGetInt64` | core `eventCapture`: integers and integral floats (`101.0`), never booleans; `telemetry.frame` also needs an unsigned `frame_id`. 1002552 also required `metrics`; 1002610 reads only `frame_id` and the capture stamp, so `metrics` is not required | macOS baseline (1002552); 1002610 帧遥测; Swift `NSNumber as? Int64` semantics |
| Video pixel to screen | Windows computed `floor((p + 0.5) * extent / pixels)` | core `frameToScreen` (`bounds.x + (p + 0.5) / pixels * width`, Desktop.position), floored to a physical pixel on Windows. The two orders can differ by one pixel when the product rounds across an integer | Swift `Desktop.position` (fallback: the original's mapping is not documented) |
| Null stamp | Windows needed at least one ordinary picture; macOS answered with the ordinary frame | unchanged: Windows keeps that host check (`pictures`) | none (host pipeline) |
| Commands against the detail picture | Windows mapped detail pixels straight to the screen | both remap them to ordinary video pixels through core `remap` (`floor((p + 0.5) · video / detail)`, relative moves rounded), then map video pixels to the screen; annotations still use the detail geometry. Fixture `remap.json` | macOS baseline; Swift `RealtimeInspection.remap` |
| Encoder target bitrate | Windows H.264 started at a fixed 4,000,000; macOS used `max(500000, 4 × pixels) × max(60, fps) / 60 × scale` | both call core `targetBitrate` / `skydive_target_bitrate` (same formula as the original Mac and Windows samples, `compare-rate.sh`, 952 groups). Windows still does not apply RTC `video_bitrate` feedback | macOS baseline W5; `ExternalScreenEncoder.targetBitrate` |

Left as it was:
- Multi-display composition, thumbnails and their hit tests stay in Swift (`MultiDisplayLayout`); the core returns
  the strip width and `{"thumbnail": [x, y]}`.
- Annotations, ink and the canvas model are not in the core yet.
