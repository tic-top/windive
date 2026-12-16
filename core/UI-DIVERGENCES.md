# UI flow and copy: how the clients differed

The baseline is our Swift client (`Onboarding.swift`, `Composer.swift`, `OpenSkydiveApp.swift`) as it was before
the move to the core; line numbers are from that version. Both clients now take their copy and flow decisions from
`core/src/ui/`.

| Topic | macOS (Swift) | Windows (C#) before | Core |
|---|---|---|---|
| Copy | English interface, own error notices in Chinese, literals in each view | English literals of its own (`RealtimeControls.cs`, `Realtime.cs`) | One catalog with the macOS texts. User decision (2026-12-16): both clients English; Windows-only texts follow the macOS categories (interface English, the client's own errors Chinese, listed in `CLIENT_ERRORS`, checked by `interface_is_english_and_errors_follow_macos`) |
| First run | welcome → permissions → shortcut → account → microphone → ready (`Onboarding.swift:7-9,228-245`) | none | Windows shows welcome, shortcut, microphone and ready. Only the official Mac endpoint requires the ChatGPT account step. A custom SD endpoint skips it, including when restoring that saved step (`tests/fixtures/ui/setup.json`). |
| Open shortcut | ⌃Space; on the shortcut step it moves the setup on (`OpenSkydiveApp.swift:1578-1584,1690`) | none | User decision (2026-12-16): Ctrl+Alt+Space, shown in the Open Skydive settings row and the shortcut step. The keymap rule (⌃ → Ctrl) gives Ctrl+Space, which switches the input method under Chinese IMEs |
| Entry | menu-bar app with the composer (`OpenSkydiveApp.swift:1448-1492`) | `--realtime --execute "task"` only | No arguments or `--realtime` opens setup, then the window with an empty task |
| Send / Stop | Send needs text, Stop while working, Send also into a running session (`Composer.swift:170-185`, `OpenSkydiveApp.swift:246-267`) | "Share screen and start", then "New session"; nothing while running | Core composer view; one native button per trailing control |
| Voice | voice-only session from the microphone button; Stop pauses commands and the microphone, `computer.stop` keeps the session (`OpenSkydiveApp.swift:269-318,528-552`) | a "Share microphone" checkbox beside a typed task | Same as macOS (`--realtime --voice`) |
| Stop keys | ⇧⌘. or Esc twice within a second (`OpenSkydiveApp.swift:1634-1643,1690-1693`) | one Esc (`Desktop.Stopped`) | `escape` op; Windows Ctrl+Shift+. (keymap cmd → ctrl) |
| Closing | the panel hides; the app stays in the menu bar (`OpenSkydiveApp.swift:1557,1620`) | closing the window quits | Windows hides to the notification area; Quit ends |
| Tasks, canvases, checkpoint | context menu (`Composer.swift:81-130`), resume is a toggle applied on the next Send | label row, canvas buttons, "Clear history", "Continue previous task" | Core menu entries; Windows right-click menu |
| Capture options | Settings only (`OpenSkydiveApp.swift:1616-1623`) | checkboxes in the window | Settings rows on both |
| Reasoning, ink, frame totals | settings for new sessions (`OpenSkydiveApp.swift:1607-1615`) | fixed `medium`, on, off (`RealtimeSessionInfo.cs:78-79`) | Settings rows; Windows passes them into the offer |
| Remember prompts | off by default; history items, checkpoint and recent prompts only when on (`OpenSkydiveApp.swift:40-42,195-198,207`) | always retained and offered | macOS |
| Session end | notices for `expired`, `protocol_error`, `server_closed`; none for an ordinary end (`OpenSkydiveApp.swift:510-522`) | "Session closed · reason", "Stopped by user", "Completed" | `closed` op |
| Command failures | Chinese table (`CommandCore.swift:60-78,169-170`) | "Realtime commands: name", English safety texts | `failure` op |
| Confirmation | "Allow this action once?", quoted action, ring hint, countdown, Deny / Allow once (`RealtimeConfirmation.swift:244-278`) | "… at the marked point? Display N", Cancel / Allow once | Catalog |
| Defaults at launch | `--latency-metrics`, `--all-displays` (`OpenSkydiveApp.swift:19-47`) | no settings window | `settings` op; both clients get the same SD settings (`tests/fixtures/ui/settings.json`) |
| Connection | Previously selected in Settings (`OpenSkydiveApp.swift:266,850-897`) | gateway required | SD only by product decision. Both default to the official URL; `SKYDIVE_SIGNAL` overrides it at launch. Both get the official session from the Codex login helper; Windows has no account step and reports a missing login when the session starts (`SESSION-DIVERGENCES.md`). |
| Include OpenSkydive windows | Settings row, off at launch (`Desktop.swift:7-11,44-48`) | own windows always excluded | Same row; on Windows the control window, previews, confirmation and canvases then skip `WDA_EXCLUDEFROMCAPTURE`; pointer overlays keep their own rule |

| Time limits | none per session; input still held 5 s after the last command is released and the queue skipped, the session goes on (`OpenSkydiveApp.swift:135-160,640-646`) | sessions ended after 180 s, and when input was held for 8 s | As macOS (`holdRelease` in `Realtime.cs`); only the synthetic tests (`--pattern`, loopback) keep their 55/80 s test timeouts |

Kept on Windows: one session per window (a new Send or Speak after a session opens a new window and starts at once),
and the takeover pause, which has no macOS counterpart.
