# History: Swift vs C# divergences

Baseline: the original Mac Skydive wins where it is documented
(macOS baseline), Swift otherwise.
The re-audit of 2026-12-16 found one documented difference, integer decoding, which is now
changed (below). Every other line here concerns behaviour the evidence does not fix.

The Rust core (`src/history/`) ports the Swift client (`Sources/OpenSkydive/RealtimeHistory.swift`
and `RealtimeArchive.swift`), which is canonical. Each line below compares Swift with the Windows
client (`Windows/RealtimeHistory*.cs`) and says which behaviour the core takes. Line numbers refer to
the working tree of `windows-frame-speed` on 2026-12-16.

Both clients now wrap the core, so the C# lines describe the Windows client before the switch
(earlier client files). The Windows wrapper keeps one stricter check: `session.created` must carry the
id that `BindSession` received from the HTTP answer.

## Behaviour

- **Attachments.** Swift transfers announced attachments: it requests each file, verifies its SHA-256 and commits the update afterwards (`RealtimeArchive.swift:116-181`, `RealtimeHistory.swift:403-421`). C# answers every attachment event with `unavailable` (`RealtimeHistory.cs:245-248`). **Core: Swift.**
- **Selected-text restore.** Swift can restore a session from selected user prompts via `init(expectedSessionID:history:stateRevision:selectedUserText:)` (`RealtimeHistory.swift:258-267`). C# has no equivalent, and its `Session` record has no `resume` or `remaining_items` (`RealtimeHistory.cs:14`). **Core: Swift** (`History::restoring`).
- **Session binding.** Swift accepts any non-empty session id unless it is resuming with an expected id (`:226-236`, `:614-616`). C# requires `BindSession(id)` before `session.created`, with an id free of whitespace and control characters (`RealtimeHistory.cs:144-152`, `:261-262`). **Core: Swift.** C#'s check is stricter but not needed: resumption already pins the id.
- **Prompt list.** Swift keeps the last 10 prompts per session snapshot, newest last, and rejects a prompt for another session with `sessionMismatch` (`:318-327`). C# keeps `RecentPrompts` newest first and silently ignores a prompt before the session is ready (`RealtimeHistory.cs:161-168`). **Core: Swift.**
- **Drafts.** Swift `Drafts` ties a selected prompt to the account and connection (`:30-87`). C# has no equivalent. **Core: Swift** (`Drafts`).
- **Continuation revocation.** In C#, `Clear()` revokes every continuation already handed out, through a shared `Permission` (`RealtimeHistory.cs:16`, `:44-55`, `:170-179`). In Swift, a `Continuation` is a value that `invalidateContinuation` cannot reach (`:308-316`); the host drops it. **Core: Swift.** The host keeps responsibility for discarding saved continuations.
- **Continuation API.** Swift `makeContinuation` and `sessionFields` take account and target and compare them with the owner (`:128-132`, `:244-256`). C# fixes the owner at construction, and `Fields` only works through the resumed history (`RealtimeHistory.cs:87-90`, `:138-159`). **Core: Swift.**
- **Memory events before the session is ready.**
  - Swift: `memory.update` and `memory.history.request` give `unavailable`; `memory.attachment.request` gives `invalidRequest` (`:393-403`).
  - C#: every `memory.*` event gives `unavailable` (`RealtimeHistory.cs:229-230`).
  - **Core: Swift.**
- **Page request errors.** Swift throws `invalidRequest`, `unavailable` or `unsupportedStream` (`:644-660`). C# sets `LastIssue` and returns no replies (`RealtimeHistoryPages.cs:117-130`, `RealtimeHistory.cs:251-255`). **Core: Swift** (`receive` returns `Err`).
- **Page expiry order.** Swift validates the request first and checks expiry second (`:644-654`). C# checks expiry first (`RealtimeHistoryPages.cs:119-123`). **Core: Swift.**
- **Duplicate JSON keys.** C# rejects objects with duplicate keys (`UniqueFields`, `RealtimeHistory.cs:344-350`, used at `:223`, `:261`, `:295`). Swift's `JSONSerialization` keeps the last value. **Core: Swift** (serde_json keeps the last value). C# is stricter here; worth adopting later, which needs a duplicate-detecting parser.
- **Update size.** C# rejects updates whose canonical body exceeds 8 MiB (`RealtimeHistoryUpdates.cs:112`). Swift has no such limit (`:521-534`). **Core: Swift.**
- **Identifier characters.** Swift rejects whitespace and Unicode Cc and Cf characters, since Foundation `controlCharacters` includes Cf (`:446-450`). C# uses `char.IsWhiteSpace || char.IsControl`, which is Cc only, so U+200B and U+FEFF pass (`RealtimeHistory.cs:322-323`). **Core: Swift.**
- **Task command errors.** Swift takes a `RealtimeCommand` and throws `command.unsupported` (`:336-357`). C# also requires unique keys in the command (`RealtimeHistory.cs:293-315`). The core takes `(type, task_id)` and returns `Failure::UnsupportedCommand`. Command parsing stays with the command code.
- **Item kind.** C# requires `kind` to be an identifier and `id` to be an identifier of at most 512 bytes (`RealtimeHistoryPages.cs:55-56`). Swift only requires strings that match the item-id pattern (`RealtimeArchive.swift:34-41`). **Core: Swift.** The result is the same, because the pattern and the kind list are stricter anyway.

## Encoding

- **Canonical JSON.** The re-encoding used for digests and stored pages differs:
  - Swift `JSONSerialization`/`JSONEncoder` with `.sortedKeys` writes integral doubles as integers, so `1.0` becomes `1` (`:532`, `RealtimeArchive.swift:71`).
  - C# `Canonical` writes number tokens as received (`RealtimeHistoryUpdates.cs:54-85`).

  **Core: Swift-like.** Integral floats below 2^53 are written as integers. Large or exponent floats may still be formatted differently from Foundation (serde writes `1e20`). Digests are only compared within one client, so this affects only the bytes of stored pages.
- **Escaping.** C# uses `UnsafeRelaxedJsonEscaping`, Swift `.withoutEscapingSlashes`. Neither escapes non-ASCII text or `/`. They may differ for rare control characters. **Core: serde_json** (escapes `"`, `\`, and C0 controls).
- **Base64.** Foundation tolerates non-zero trailing bits. C# `Convert.FromBase64String` accepts whitespace, which C# rejects separately (`RealtimeHistoryUpdates.cs:42`). **Core: Foundation-like** (padding required, no whitespace, trailing bits allowed).
- **Integer fields.** Swift decodes through `JSONDecoder` after re-serialising. C# uses `TryGetInt64`. **Core: the original's Codable `Int`** (re-audit 2026-12-16). The original reads `task_id:Int` (macOS baseline, ) and `state_revision:Int?`/`window_index:Int?` () through keyed containers. Swift `JSONDecoder` takes `1.0` and `1e0` as 1 and rejects `1.5` and `true`. The core did the same as C# and rejected `1.0`. It now accepts integral floats in every history integer field (`json::integer`). Fixtures: `tasks.json` dismisses task `1.0`; `restore.json` rejects `page_index: 0.5`.

## Shared quirks kept

- **Empty first page.** `packPages` (`:695-716`, `RealtimeHistoryPages.cs:99-114`) reserves room for a comma even before the first record. A lone record that exactly fills a 256 KiB page is therefore preceded by an empty `[]` page. Pinned in `tests/fixtures/history/restore.json`.

## Not ported, or ported differently

- `Failure.probeFailed` is test-only and was dropped.
- **Clock.** Swift `receive(_:)` and `makeContinuation(accountID:target:)` read `Date()` (`:244`, `:356-358`). The core always takes `now`, in Unix seconds, from the caller.
- **Transfer ids.** Swift uses `UUID().uuidString` (`RealtimeArchive.swift:143`). The core uses a seeded splitmix64 formatted as a version-4 UUID. Hosts call `History::seed_transfer_ids` with random bits.
- **Drafts tokens.** Swift's `generation` and `connection` are random UUIDs; the core uses per-instance counters. Only equality matters.

## Probe coverage

The offline ledger uses a local VFS and storage contract. Its file command names, example paths and attachment limit follow the evidence in issue 115. File update fields and patch semantics still need protocol verification. See [Offline history ledger v4](HISTORY-LEDGER.md).

Every assertion in `RealtimeHistory.probe()` and its helpers maps to a fixture step or a Rust unit test, as does `RealtimeArchive.probeAttachments`: about 100 guard statements, 300 conditions, 14 `rejects` and 8 `catch` checks. Each probe section maps as follows:

| Swift probe | Covered by |
|---|---|
| `probe()`, local snapshot part | `tests/fixtures/history/local.json` |
| `probe()`, selected-text restore part | `restore.json` |
| `probeMemory` | `memory.json` |
| `probeTasks` | `tasks.json` |
| `probeContinuation` | `continuation.json` |
| `probeStoredItems` | `stored-items.json` |
| `probeAttachments` | `attachments.json` |
| `probeDrafts` | Rust unit test `history::drafts::tests::probe_drafts`; drafts hold opaque tickets, which the fixture format does not model |

Assertions that compare a transfer id with `UUID(uuidString:)` map to `${var}` bindings, which require UUID shape. Swift's check that a reply has 4 keys maps to an exact reply match.
