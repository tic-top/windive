# Connection reservation experiment

The core models an in-memory reservation slot with caller-provided deadlines and explicit refusal events. The live clients continue using the ordinary `POST /realtime/sd` path. Integration with the unified str0m transport depends on confirmed support, authorization, refusal and cancellation semantics, and signaling and `session.created` identity checks.

## Local ABI version 1

`skydive_reservation_new` creates one empty slot at generation zero. `skydive_reservation_call` takes a NUL-terminated UTF-8 JSON request with `version`, `generation`, `now`, and `event`. `event.type` selects the operation. Successful replies contain `version`, `generation`, `phase`, and `action` (an object or `null`). Free reply strings with `skydive_string_free`. Calls on a live handle serialize in the ABI. Free the handle once all calls have returned. Each handle is independent and lives in memory.

The caller supplies unsigned monotonic milliseconds and an absolute `deadline` in the same local clock. The deadline is exclusive and applies during preparation and until consumption. For the current generation the core uses the highest observed time. A mismatched generation returns `staleGeneration` with the current generation and leaves state and time intact. The caller serializes scope changes and action execution with its transport lifecycle, retries a still-authoritative scope change on a generation conflict, and waits for success before using the slot under that scope. Check action generations before dispatch. Cleanup for an invalidated generation still runs after the generation changes.

| Event | Transition and action |
|---|---|
| `setScope` with `account` and `target` | Uses the history scope's validation and byte comparison. A different scope (including loss of account or an invalid target) advances the generation and invalidates any active attempt. |
| `reserve` with `deadline` | On a valid scope with an empty slot or finished attempt, advances the generation and emits `prepare`. |
| `ready` with nonzero integer `handle` | Completes preparation and retains the first synthetic handle. Additional completions return `unexpectedReady`. The host owns generation-associated resources and releases any unclaimed handle from an obsolete or duplicate completion. |
| `consume` | Claims a ready handle once, moves to `consumed`, and emits `connectReserved`. A reply without an action grants no claim. |
| `refused` with `stage` | `preparation` invalidates an attempt still preparing. `reservedConnection` after consumption and before confirmation moves to `fallback` and emits `connectOrdinary` once. The host closes the reserved attempt when executing this action. |
| `connected` with `path` | After identity verification by the caller, confirms the active `reserved` or `ordinary` path and emits `connectionReady` once. Late success from the reserved path after fallback has no effect. |
| `tick` or `cancel` | `tick` checks the deadline. `cancel` invalidates active work. An accepted current-generation event checks the deadline before proceeding, with a scope change taking priority. |

Each action carries the generation of the affected attempt. `invalidate` also carries the reason (`scopeChanged`, `expired`, `cancelled`, or `refused`). The action set only manages connections. A future host may release its existing task gate after `connectionReady`, with task ownership and deduplication remaining in that host. `connectOrdinary` grants one connection attempt with zero task submissions. A service refusal, generic transport failure, or STUN error has no automatic mapping to the synthetic `refused` event.

Initial ordinary connections run through the existing foreground session path. P2 needs to coordinate selection of that path with the experimental slot. A `null` action can result from a repeated consume and grants no permission to dial. The `consumed` and `fallback` phases name the selected path. `connectionReady` is the one-time confirmation of that path.
