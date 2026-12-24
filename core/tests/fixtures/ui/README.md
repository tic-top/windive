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

The stateless `menu` request takes `connected`, `rememberPrompts`, `rememberTasks` and
`resumeNext` (booleans), `saved`? {`canResumeRemotely`, `hasTaskNotes`,
`historyItemCount`}, `canvases` [{`title`, `open`, `retained`}],
`previousTasks`, `tasks` [{`title`, `state`}] and `recentPrompts` [string]. It
answers `{canResume, items}`.

The stateless `statusMenu` request takes `setupComplete`, `visible`, `active`, `keepSession`
and `quitting` (booleans) and answers `composer`, `stop`, `settings`, `about` and `quit`, each
{`title`, `enabled`}; `composer` also has the `action` (`continueSetup`, `show`, `hide`,
`stopAndHide`). `sessionId` takes `id` and `copied` and answers null without an ID. `about` takes `version` and `build` and fills a missing one. `developer` takes
`platform`, `stored`, `recordingBusy` and optionally the display's `native` size in pixels and `displayFrameRate`, and
answers {`visible`, `title`, `rows`}; a row has a `section`.

The floating bar is one handle. `bar` takes `event` (`synchronize`,
`outsidePress`, `orbPress`, `collapse`, `showVoice`, `leaveInput`), `at` (seconds) and `facts`
{`text`, `fitsOneLine`, `textHeight`, `voiceOn`, `voiceStarting`, `muted`, `session`, `working`,
`paused`, `task`, `interrupted`, `replacing`, `serverClosed`, `checkingSafety`, `menuOpen`} and
answers `{form, textHeight, rows {top, below, bottom}, microphone, composing, placeholder, closed, deadline}`.
`textHeight` in `facts` is the height of the wrapped text in the expanded input. The answer is
the height to show: 0 unless the form is `expanded`, and never less than the last one within 0.3 s
of an edit. `interrupted` is a short network interruption, `replacing` a connection being
replaced, `serverClosed` that the server closed the last one. `placeholder` replaces
the caption of the empty input when not null, `microphone` is the button's value
(`composing`: the text of a failed request is open for editing, until the bar folds, `leaveInput` or something is sent; a text that was too long to send does not count),
and `closed` the sources whose notice the user dismissed or another notice replaced
since the last call, so the source can keep it closed. The host calls it again at
`deadline`. `nextAnimation` answers how a request sent now would move: `pill`,
`blossom`, `droplet`, or `null` for the orb and for a shown `work` notice. The host asks before it
sends, starts the motion, then marks the sent request with `submitted` and that `animation`.

A notice belongs to one source (`usage`, `latency`, `denial`, `check`, `voice`,
`work`): `notice` with `issue` takes a row of the issue table, `message` is its text
instead, and with neither it clears the source. The caller may add `detail`,
`actionTitle` (the button then answers action `source`), `link` (one that is not `https` is left out and the notice stays),
`approval` and `dismissible`. A shown notice also has `lines`, the most it may take.
`check` comes from `checkingSafety`; a `latency` notice keeps the voice orb from
folding. `dismissNotice` answers whether anything was dismissed. `form`, `pill` and
`issue` are the same rules without a handle.

A failed request lives on the same handle as the bar. `failed` takes the `draft` the input
holds, the `text` that was not sent, whether the session was `voice`, its cause (`serverCode` with `serverType`,
or `category`, with `connected` for `transport`), the `message` and a `title` that replaces the
issue's. It shows the `work` notice and answers the new `draft`: the text goes into an empty
draft, otherwise the notice keeps it while its button is Retry or Edit. `retry` answers what to
`send` or whether to start `voice` and changes nothing; the host reports an accepted request with
`sent`, which drops a kept text, as does `dismissNotice` for `work`. `edit`, and `release` when
something else takes the notice's place, put a kept text back before the draft; `release` also takes
a `text` that a stopped start never sent. `restore` puts a `text` before the draft and leaves the
failure alone. All but `retry` answer `{draft}`. `fits` says whether `text` is within the length limit.

The keyboard capture of the macOS composer is one handle. `keyboardBegin` takes the setting
(`mode`), the input `source` (`keyboardLayout`, `inputMode`, `inputMethod`, `unknown`), what the host
sees, our own `shortcuts`, those of `others` with the `names` of the keys, and `asked` (the user opened or
clicked the composer). It answers `captures`, or why it `refused` and whether the composer then `claims` the
ordinary focus. `keyboardKey`
takes one key event and answers its `route` (`desktop`, `composer`, `both`, `swallowed`) and why the
capture `ended`, if it did. `keyboardWatch` is sent every `watch` seconds, `keyboardEnd` when the
host ends it. The event tap stays while `listens`; `claims` asks for the ordinary focus instead.

The prompt history lives on a handle. `promptsOpen` takes the stored `items` [string],
`promptsRecord` a sent `text`, `promptsClear` the `text` the input holds; each answers `{items, recent}`:
`items` is what the host stores (oldest first, at most 100), `recent` what the menu
lists (newest first, at most ten, no repeats). `promptsClear` adds `clearsText`: the
input held one of the prompts and is emptied with them. `promptsRecall` takes `up`, `text` (what
the input holds) and `firstLine` (the input is empty, all selected, or its caret is on
the first line) and answers the text to show, or null to let the key move the caret. With `sending`,
a first request on its way, it answers null and keeps its place. A reconnect after that
request was sent is not `sending`.

The permission sidebar beside System Settings is one handle. `sidebarOpen` takes
`permission` (`control`, `capture`), `application` and `touchID`. `sidebarTick` takes what the
host sees: `at` (seconds), `settings` (its process), `front` {`pid`, `bundle`}, `windows` in
front-to-back order, `access` once the grant was read and `own`, this process. It answers `state`
(`shown`, `hidden`, `ended`), the `stage`, the current `step`, the `steps` with their emphasised
parts, `preflight` (the number of a check the host must run and answer with `sidebarPreflight`),
`readAccess` and `wait`, the seconds until the next tick. `enters` allows the permission row to
fly to the panel when it first appears: no sheet is open and the guide is on its first step.
`ended` comes when the grant settled or System Settings quit, when it did not launch within 60 seconds
or its main window did not appear 5 seconds after that, and when that window is missing from 10 ticks in a
row while System Settings is in front. `sidebarClick` takes a released click,
`sidebarWidth` and `sidebarPlace` answer where the panel fits.

The exercises live on the setup handle. `open` accepts `practice`, the settings the
original gets from its server (`screens`, `phrases`, `calendar_variant`,
`expense_item_count`); absent or invalid settings mean the default three. `practice`
takes an `action`: `edit` {`field`, `text`}, `leave` {`field`} and `submit` for the form,
`day` {`second`}, `select` {`y` in minutes}, `nudge` {`later`} and `schedule` for the
calendar, `drag` {`edge`, `x`, `width`}, `nudge` {`edge`, `later`} and `save` for the
podcast, `toggle` {`row`} and `remove` for the ledger. The view's `practice` holds the
exercise's `page`, and `advanceMs` once it is achieved: the host sends the `advance`
event after that time.

The stateless `scroll` request takes `container`, `content`, `inset`, `at` and a `move`
(`press` {`y`}, `drag` {`y`, `grab`}, `wheel` {`delta`, `precise`}, `show` {`top`,
`bottom`}) and answers {`visible`, `at`, `thumb`, `offset`, `percent`, `grab`}.
`recording` answers the podcast as a base64 WAV and its bars.

| File | Covers |
|---|---|
| `setup.json` | macOS steps, buttons, permission rows, back and forward, saved step; Windows skipping the steps that do not apply and its microphone privacy text |
| `practice.json` | the four exercises, settings, order, skipping, going back, advancing, the ready step, the scrollbar |
| `composer.json` | caption, trailing controls, the hover × (`dismiss`) and compact pill layout for idle, typing, working, voice starting, locally buffered speech, voice, muted, coach |
| `keyboard.json` | the setting with every input source, what is captured, passed on or swallowed, Secure Input, password fields, everything that ends the capture and the releases after it |
| `menu.json` | `canResume`, resume toggle, history count, canvases, tasks, prompts (prefixes), clear, settings |
| `status-menu.json` | the status menu for every combination of setup, visibility, session and the keep-session setting, while quitting, and the About texts |
| `developer.json` | the developer page: hidden by default, rows, defaults, limits and stored values |
| `prompts.json` | recording, the repeated last prompt, walking up and down, the saved draft, an edited prompt, the caret off the first line, clearing with a recalled or another text in the input |
| `settings.json` | macOS and Windows rows, titles, help, launch defaults from arguments, change effects |
| `bar.json` | text, voice, submissions, notices and work combined: form, up to three rows, what clears, replaces and closes a notice, caller-supplied text, next deadline |
| `sidebar-coordinator.json` | a whole request: preflight, authentication, grant, another application in front, System Settings closing |
| `stop.json` | the Esc-twice stop (within one second, repeats and injected keys filtered by the host) |
| `denial.json` | the blocked action card: action and reason lines, the approval text, no Approve without an action or a session to continue |
| `copy.json` | texts and placeholders, command failure notices, `session.closed` notices, the catalog |
