# Commands fixtures

Language-neutral replays of the command queue, drafts, safety checks, receipts, freshness,
confirmation rules and action translation (`src/commands`). Each file is
`{"name", "source", "steps": [...]}`; `source` names the probes and tests the vectors came from.

A step is `{"on"?, "request", "expect"?, "repeat"?, "each"?}`:
- `on` names a session handle (created on first use); without it the request is stateless.
- `request` is sent unchanged to `skydive_commands_call` (see `src/commands/api.rs` for the ops).
- `expect` must be contained in the response: objects match by subset (recursively), arrays
  element by element with the same length, numbers by value.
- `repeat: n` sends the request `n` times; `each: n` sends it `n` times with `"{i}"` in strings
  replaced by `0…n-1` (and `"{#}"` by the number itself).

Values may use macros: `{"$repeat": [value, n, start?]}` (an array of `n` copies with `{i}`
substituted), `{"$text": [s, n]}` (`s` repeated) and `{"$concat": [array, …]}`.

The op `fixtureTranscript` runs a fixture and returns every call it made as
`[{session, request, response}]`. Hosts replay that list through their own JSON codec and the
C ABI on fresh handles and require identical responses: `cargo test` (`tests/commands_fixtures.rs`),
Swift (`OpenSkydive --commands-probe`) and C# (`Tests/NativeCommands`).

`keymap.json` holds every row of `core/KEYMAP.md` for both platforms. A step can carry `codes`,
which hosts read from the file and test against their own key tables. For macOS, `codes` lists
`[CGKeyCode, CGEventFlags of the key-down]` per chord, and the Swift probe checks them with
`Desktop.shortcut`. For Windows, `codes` lists the virtual keys of each chord in press order, and
`Tests/NativeCommands` checks them through `NativeCommands.Translate` and `Desktop.PlanKeys`.
