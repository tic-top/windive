# UI flow and copy fixtures

Language-neutral checks for `core/src/ui/` (string catalog, setup steps,
composer controls, composer menu, settings, notices), replayed by
`cargo test` (`tests/ui_fixtures.rs`), the macOS app (`--mac-probe`, through
`UICore.probeFixtures`) and `tests/WindowsUI`.

A fixture is `{name, source, steps}`. A step is `{on?, request, expect?}`:
`on` names a handle (created on first use; absent for stateless ops),
`request` is one `skydive_ui_call` request and `expect` must be contained in
the response (objects by key, arrays element-wise). `$text` and `$concat`
expand as in the commands fixtures. `fixtureTranscript` checks every
expectation and returns `[{session, request, response}]`; hosts send each
request again through their own JSON codec and the C ABI and must get the
same response.

The stateless `menu` request takes `connected`, `rememberPrompts` and
`resumeNext` (booleans), `saved`? {`canResumeRemotely`, `hasTaskNotes`,
`historyItemCount`}, `canvases` [{`title`, `open`, `retained`}],
`previousTasks`, `tasks` [{`title`, `state`}] and `recentPrompts` [string]. It
answers `{canResume, items}`.

| File | Covers |
|---|---|
| `setup.json` | macOS steps, buttons, permission rows, back and forward, saved step; Windows skipping the steps that do not apply and its microphone privacy text |
| `composer.json` | caption, trailing controls, the hover × (`dismiss`) and compact pill for idle, typing, working, voice starting, locally buffered speech, voice, paused, coach |
| `menu.json` | `canResume`, resume toggle, history count, canvases, tasks, prompts (prefixes), clear, settings |
| `settings.json` | macOS and Windows rows, titles, help, launch defaults from arguments, change effects |
| `stop.json` | the Esc-twice stop (within one second, repeats and injected keys filtered by the host) |
| `copy.json` | texts and placeholders, command failure notices, `session.closed` notices, the catalog |
