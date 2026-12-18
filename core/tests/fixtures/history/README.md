# History fixtures

Language-neutral replays of history and the offline ledger. Rust, Swift and C# replay these files. Each file is
one scenario: `{"name", "source", "let"?, "steps": [...]}`. Steps run in order and share named
histories, continuations and snapshots.

`ledger-format/known-answer.json` pins the v4 SQL schema, account tag, scope token, slot, AAD and sealed rows. Rust checks the ABI contract. Swift and C# read the same fixture rows and authenticate rows written by their storage adapters against the fixture key and AAD. The fixture ciphertext uses fixed nonces and a synthetic key.

## Values

Values are expanded before use. A single-key object whose key starts with `$` is a macro:

| Macro | Value |
|---|---|
| `{"$let": "name"}` | the file's `let.name`, expanded |
| `{"$continuation": "name"}` | the opaque blob from a named continuation |
| `{"$repeat": [text, n]}` | `text` repeated `n` times |
| `{"$concat": [s, …]}` | the strings joined |
| `{"$base64": {"utf8": s}}` / `{"$base64": {"byte": b, "count": n}}` | standard base64 of those bytes |
| `{"$merge": [obj, …]}` | shallow merge, later keys win |
| `{"$without": [obj, [keys]]}` | `obj` without `keys` |
| `{"$chunk_data": {"json": v, "split": s, "index": i}}` | base64 of chunk `i` of `v` encoded as sorted-key compact JSON, split by `s` |

A split `s` is one of these:
- `"halves"`: two parts, cut at `len / 2`.
- `{"block": n}`: consecutive `n`-byte parts.
- `{"pad_total": t, "first": f, "rest": r}`: left-pad with spaces to `t` bytes, then one `f`-byte part followed by `r`-byte parts.

The JSON encoding only has to be valid. The split works on whatever bytes the replayer produced.

A string `"${name}"` is a variable:
- In an expected reply, the first use binds it to the actual string, which must be UUID-shaped; later uses compare against it.
- In an input, it is replaced by the bound value.

Numbers compare by value, so `10` equals `10.0`.

## Steps

`now` is wall-clock Unix seconds and defaults to `1800000000`. `error` names the expected failure
(`sessionMismatch`, `invalidArchive`, `invalidRequest`, `invalidUpdate`, `invalidAttachment`,
`unavailable`, `unsupportedStream`, `unsupportedCommand`). Without `error`, the step must succeed.

| `op` | Fields | Does |
|---|---|---|
| `new` | `as`, optional `account`/`target`/`retain` | without `target`, a history with no owner; otherwise owned by account/target |
| `resume` | `as`, `session_id`, `continuation`, `account`, `target` | resumes a saved continuation |
| `restore` | `as`, `session_id`, `history`, `revision`, `user_text` | restores selected user prompts |
| `receive` | `on`, `event`, `now`; checks `replies`, `reply_count`, `issue`, `repeat`, `chunk_bytes_each`, `pages` | feeds one server event |
| `chunked` | `on`, `update`, `update_id`, `split`, `now`, `between` | sends `update` as `memory.update` chunks; each must reply `[]` with no issue; runs `between` steps after every chunk but the last |
| `record` | `on`, `text`, `session_id` | records a sent prompt |
| `snapshot` | `as`, and `on` or `continuation` | saves a local snapshot |
| `restore_local` | `on`, `snapshot`, `from`, `into` | copies saved prompts into the current session |
| `continuation` | `on`, `account`, `target`, `now`, `expect` (`null` or a subset of `can_resume`/`has_task_notes`/`items`), `as` | makes, checks and optionally saves a continuation |
| `session_fields` | `continuation`, `account`, `target`, `expect` | the resume offer fields |
| `checkpoint_fields` | `history`, `revision`, `last_update_id`, `expect` | a session's checkpoint offer |
| `make_pages` | `number`, `user_text`, `page_bytes` | page packing |
| `apply_task` | `on`, `type`, `task_id` (may be absent), `result` | a `computer.task.*` command |
| `close`, `clear_selected_text`, `invalidate` | `on` | lifecycle calls |
| `take_attachment` | `on`, `id`, `expect` (base64 or `null`) | takes a received attachment |
| `ledger` | `request`, optional `from`/`as`, `expect` | calls a ledger operation, selects and saves opaque snapshots by name, and checks the result without the candidate snapshot |
| `check` | `on`, then any of `tasks` (`[[id, title, state]]`), `task_ids`, `task_states`, `previous_task_ids`, `texts` (`null` = no snapshot), `session_id`, `issue`, `attachments` | compares state |

`pages` decodes `memory.history.page` replies. Every chunk must have:
- the given `origin_revision` and `page_index`,
- sequential `chunk_index` and a `chunk_count` equal to the number of replies,
- at most 32768 bytes of data,
- at most 64 KiB on the wire once an `event_id` is added.

The joined data must be a JSON array. Each item must contain the expected subset of `items`, none of the `absent` keys, and exactly `item_keys` keys when that is given.
