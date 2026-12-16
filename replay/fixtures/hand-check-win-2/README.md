# hand-check-win-2

A manual Windows hand-check run on a Windows test machine (2026-12-16). The page records come from that run's page.jsonl
(old format: its log lines, converted to records; small mousemoves were not logged then). The command
send and result times are **synthesized** from the page log, because the gateway's times were not
retrieved: the batch is sent as the motion begins (14719 ms), each result where the page shows the next
step starting, the NACK at the time the page reported (2651 ms after the walk began). Times are page ms.

What happened: the pointer left the page at 14804 ms and the page saw nothing until B3 at 15895 ms, so B1
and B2 were under a window (most likely the OpenSkydive control window). The re-entry at (969,315) is not a
jump back. Expected: hover ✗ naming B1 and B2 as covered; scroll, return and takeover ✓.
