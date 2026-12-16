# Session and NACK fixtures

Language-neutral replays for `skydive_session_call` (this folder) and
`skydive_nack_call` (`../nack`). The Rust core (`tests/session_fixtures.rs`),
Swift (`OpenSkydive --mac-probe`, `RealtimeSessionInfo.probe`) and .NET
(`tests/WindowsSession`) replay the same files through the C ABI.

Each file is `{"name", "source", "steps": [...]}`. A step is
`{"handle", "request", "response"}`, plus an optional `comment` the replays
ignore:

- `handle` names a handle created on first use (a session handle here, a NACK
  tracker in `../nack`), or is `null` for a stateless call.
- `request` is sent unchanged; `response` must equal the reply exactly, where
  numbers compare by value (`2` equals `2.0`).

The request protocol is documented in `core/src/session_api.rs`. NACK times are
integer nanoseconds relative to the capture origin. Observations returned by
`beforeFrame` are deterministic per handle (`session` starts at 1 and `reset`
increments it), so fixtures pass them back literally.

`account.json` covers the stateless `account` op (the ChatGPT account a
session token carries); Swift and .NET also send its tokens through their
`accountID` / `AccountID` wrappers.

`login.json` checks desktop sign-in using synthetic replies. The Swift and .NET
wrappers replay each case, including an opaque token without an account ID,
API key mode, and missing or unrecognized login information.

`source` names the evidence or the Swift code the expectations come from. Expected
values were written by hand from those sources, not taken from core output.

`../../../../tests/SessionEvents.json` is the older row format (`event` plus the
expected `reply` type, `label`, `input`, `output`, and a window index of 2), kept because
both clients replayed it before the core existed. `tests/session_fixtures.rs` replays it too.
