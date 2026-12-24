# Diagnostics fixtures

Replays for `skydive_diagnostics_call` in the session fixture format
(`../session/README.md`): `{"name", "source", "steps"}` with
`{"handle", "request", "response"}` per step. The Rust core
(`tests/session_fixtures.rs`), Swift (`SessionDiagnostics.probe` in
`OpenSkydive --mac-probe`) and .NET (`tests/WindowsSession`) replay the same files.

Ops with a handle: `record` (`line`, one latency-log JSON line), `outcome`
(`message`, the notice the client would show) and `report` (`createdMs`,
`device`, `app`, `private`, optional `maxBytes` from 512 to 262144). Without a
handle: `endpoint` and `response` (`status`, `body`).

- `report.json`: every record kind, the allowlist, pointer coalescing, rejected
  lines, literal and pattern redaction, device and app fields.
- `redaction.json`: path, URL query, JWT, bearer, `sk-`, UUID and long token
  redaction on a macOS report.
- `safety.json`: a stopped safety check reports only its fixed text, while the notice
  keeps the explanation.
- `outcome.json`: which session ends offer a report.
- `truncation.json`: the 10-sample cap, the size limit keeping start and stop,
  and `tooLarge`.
- `upload.json`: the endpoint and every reply class, and which ones keep the retry button.

Expected reports were written as objects by hand from the rules above and
serialized with sorted keys and no spaces, as the core does.
