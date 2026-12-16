# Inspection: what changed when both clients moved to the core

The core follows the Swift client. Each row says how the clients differed before and what both do now.

| Topic | Before | Now (both clients) |
|---|---|---|
| Ordinary video size | Windows took 41% of the native pixels | 41% of the logical points (`native / scale`, `scale = dpi / 96` from `GetDpiForMonitor`); same as macOS. At 100% scaling nothing changes |
| Detail size | Windows fitted 78% of the native pixels | 78% of the logical points, at most 2048 blocks. On a 150% display the detail picture is smaller than before (2560×1600 gives 1332×832 at 150% and 1600×1000 at 125%, not 1792×1120) |
| Picture registry and acknowledgement | Windows kept its own 1024-stamp queue and acknowledged in `Observe` | the core keeps both; a stamp acknowledges only if it equals the encoded detail picture and the latest capture, before the 3 s deadline |
| `ready` updates | Windows acknowledged on a `ready` update's arrival, macOS when the command runs (`geometry`) | both go through core `geometry`. Windows still calls it on arrival, because its command queue waits for the inspection; macOS reports the inspection result asynchronously and calls it at execution. Start events, frame telemetry and ready commands are matched the same way |
| Frame size of a stamped command on Windows | `TryGetFrameSize` refused the pending detail stamp | it is core `geometry`, so a command naming the encoded detail picture acknowledges it, as on macOS |
| Which events name a capture | Windows read `input_video_capture_ntp_ms` with `TryGetInt64` | core `eventCapture`: integers and integral floats (`101.0`), never booleans (Swift `NSNumber as? Int64`); `telemetry.frame` also needs an unsigned `frame_id` and an object `metrics` |
| Video pixel to screen | Windows computed `floor((p + 0.5) * extent / pixels)` | core `frameToScreen` (`bounds.x + (p + 0.5) / pixels * width`, Swift `Desktop.position`), floored to a physical pixel on Windows. The two orders can differ by one pixel when the product rounds across an integer |
| Null stamp | Windows needed at least one ordinary picture; macOS answered with the ordinary frame | unchanged: Windows keeps that host check (`pictures`) |
| Commands against the detail picture | Windows mapped detail pixels straight to the screen | both remap them to ordinary video pixels through core `remap` (`floor((p + 0.5) · video / detail)`, relative moves rounded; Swift `RealtimeInspection.remap`), then map video pixels to the screen; annotations still use the detail geometry. Fixture `remap.json` |

Left as it was:
- Multi-display composition, thumbnails and their hit tests stay in Swift (`MultiDisplayLayout`); the core returns
  the strip width and `{"thumbnail": [x, y]}`.
- Annotations, ink and the canvas model are not in the core yet.
