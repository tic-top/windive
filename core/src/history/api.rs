//! JSON request/response surface of [`History`], used by the C ABI
//! (`skydive_history_call`) and by the fixture runner.
//!
//! A request is `{"op": name, ...fields}`. The response is `{"ok": value}`
//! or `{"error": failureName}` (plus `"message"` for malformed requests);
//! calls on a history also carry `"state"`, so hosts can refresh their
//! cached task list, prompts and last issue without another call.
//!
//! | op | fields | ok |
//! |---|---|---|
//! | `open` | `mode`: `new` \| `owner` (`account`?, `target`, `retain`?) \| `resume` (`sessionId`, `continuation`, `account`?, `target`) \| `restoring` (`sessionId`, `history`, `revision`, `userText`); `seed`? | `null` (the history is replaced only on success) |
//! | `receive` | `event` | replies to send, in order |
//! | `applyTask` | `type`, `taskId`? | whether the last active task ended |
//! | `recordSelectedText` | `text`, `sessionId` | `null` |
//! | `restoreLocal` | `snapshot`, `from`, `into` | `null` |
//! | `clearSelectedText`, `invalidateContinuation`, `close`, `state` | | `null` |
//! | `makeContinuation` | `account`?, `target` | `null` or `{continuation, canResumeRemotely, hasTaskNotes, historyItemCount, sessionId, texts}` |
//! | `snapshot` | | `null` or a snapshot blob |
//! | `takeAttachment` | `id` | base64 bytes or `null` |
//!
//! Without a history (null handle): `sessionFields` (`continuation`,
//! `account`?, `target`), `continuationSnapshot` (`continuation`),
//! `checkpointFields` (`history`, `revision`, `lastUpdateId`?), `makePages`
//! (`number`, `userText`; ok: base64 pages) and `fixtureTranscript`
//! (`fixture`; see [`super::fixture`]).
//!
//! `continuation` and `snapshot` values are opaque blob strings (JSON text
//! the hosts never parse) produced by this module; hosts store them and pass
//! them back unchanged.

use serde_json::{json, Value};

use super::json::base64_encode;
use super::{make_pages, Continuation, Failure, History, LocalSnapshot, Session, UserText};

enum Error {
    Failure(Failure),
    Bad(String),
}

impl From<Failure> for Error {
    fn from(failure: Failure) -> Self {
        Self::Failure(failure)
    }
}

type Outcome = Result<Value, Error>;

fn bad(message: impl Into<String>) -> Error {
    Error::Bad(message.into())
}

fn text<'a>(request: &'a Value, key: &str) -> Result<&'a str, Error> {
    request.get(key).and_then(Value::as_str).ok_or_else(|| bad(format!("{key} must be a string")))
}

fn optional_text<'a>(request: &'a Value, key: &str) -> Result<Option<&'a str>, Error> {
    match request.get(key) {
        None | Some(Value::Null) => Ok(None),
        Some(Value::String(value)) => Ok(Some(value)),
        Some(_) => Err(bad(format!("{key} must be a string or null"))),
    }
}

fn continuation(request: &Value) -> Result<Continuation, Error> {
    let blob = text(request, "continuation")?;
    serde_json::from_str(blob).map_err(|_| bad("invalid continuation blob"))
}

fn session(request: &Value) -> Result<Session, Error> {
    request.get("history").and_then(Value::as_object).and_then(Session::decode).ok_or_else(|| bad("invalid history"))
}

fn user_texts(request: &Value) -> Result<Vec<UserText>, Error> {
    let texts = request.get("userText").and_then(Value::as_array).ok_or_else(|| bad("userText must be an array"))?;
    texts
        .iter()
        .map(|text| {
            Some(UserText {
                history_id: text.get("history_id")?.as_str()?.to_owned(),
                id: text.get("id")?.as_str()?.to_owned(),
                task_ids: text.get("task_ids")?.as_array()?.iter().map(Value::as_i64).collect::<Option<_>>()?,
                created: text.get("created")?.as_f64()?,
                expires_at: text.get("expires_at")?.as_f64()?,
                revision: text.get("revision")?.as_i64()?,
                text: text.get("text")?.as_str()?.to_owned(),
            })
        })
        .collect::<Option<_>>()
        .ok_or_else(|| bad("invalid userText entry"))
}

fn seed(request: &Value) -> Result<Option<u64>, Error> {
    match request.get("seed") {
        None | Some(Value::Null) => Ok(None),
        Some(Value::String(text)) => text.parse().map(Some).map_err(|_| bad("seed must be a u64")),
        Some(value) => value.as_u64().map(Some).ok_or_else(|| bad("seed must be a u64")),
    }
}

fn tasks(summaries: &[super::TaskSummary]) -> Value {
    summaries.iter().map(|t| json!({"id": t.id, "title": t.title, "state": t.state})).collect()
}

/// What hosts cache after every call.
pub fn state(history: &History) -> Value {
    json!({
        "tasks": tasks(&history.task_summaries()),
        "previousTasks": tasks(history.previous_task_summaries()),
        "localSnapshot": history.local_snapshot().map(|s| json!({"sessionId": s.session_id(), "texts": s.texts()})),
        "lastIssue": history.last_issue().map(Failure::name),
        "attachmentIds": history.received_attachment_ids(),
    })
}

fn continuation_info(made: &Continuation) -> Outcome {
    let blob = serde_json::to_string(made).map_err(|e| bad(e.to_string()))?;
    Ok(json!({
        "continuation": blob,
        "canResumeRemotely": made.can_resume_remotely(),
        "hasTaskNotes": made.has_task_notes(),
        "historyItemCount": made.history_item_count(),
        "sessionId": made.snapshot().session_id(),
        "texts": made.snapshot().texts(),
        "tasks": tasks(&made.task_summaries()),
        "exitKind": made.exit_kind(),
    }))
}

fn exit_kind(request: &Value) -> Result<Option<&'static str>, Error> {
    super::parse_exit_kind(optional_text(request, "exitKind")?)
        .map_err(|_| bad("exitKind must be appQuit or unexpectedExit"))
}

fn snapshot_blob(snapshot: &LocalSnapshot) -> Outcome {
    serde_json::to_string(snapshot).map(Value::String).map_err(|e| bad(e.to_string()))
}

fn open(history: &mut History, request: &Value) -> Outcome {
    let seed = seed(request)?;
    let mut opened = match text(request, "mode")? {
        "new" => History::new(),
        "owner" => {
            let retain = request.get("retain").and_then(Value::as_bool).unwrap_or(false);
            History::with_owner(optional_text(request, "account")?, text(request, "target")?, retain)
        }
        "resume" => History::resume(
            text(request, "sessionId")?,
            continuation(request)?,
            optional_text(request, "account")?,
            text(request, "target")?,
        )?,
        "restoring" => {
            let revision = request.get("revision").and_then(Value::as_i64).ok_or_else(|| bad("revision"))?;
            History::restoring(text(request, "sessionId")?, session(request)?, revision, &user_texts(request)?)?
        }
        mode => return Err(bad(format!("unknown mode {mode}"))),
    };
    if let Some(seed) = seed {
        opened.seed_transfer_ids(seed);
    }
    opened.keep_running(history);
    *history = opened;
    Ok(Value::Null)
}

fn on_history(history: &mut History, op: &str, request: &Value, now: f64) -> Outcome {
    match op {
        "open" => open(history, request),
        "receive" | "receiveBound" => {
            let event = request.get("event").ok_or_else(|| bad("missing event"))?;
            if op == "receiveBound" {
                let replies = history.receive_checked(event, now, Some(&request["expectedSessionId"]))?;
                return Ok(json!({"replies": replies, "closed": history.closed}));
            }
            Ok(Value::Array(history.receive(event, now)?))
        }
        "stream" => {
            let (replies, more) = history.stream()?;
            Ok(json!({"replies": replies, "more": more}))
        }
        "applyTask" => Ok(json!(history.apply_task(text(request, "type")?, request.get("taskId"))?)),
        "recordSelectedText" => {
            history.record_selected_text(text(request, "text")?, text(request, "sessionId")?)?;
            Ok(Value::Null)
        }
        "restoreLocal" => {
            let snapshot: LocalSnapshot =
                serde_json::from_str(text(request, "snapshot")?).map_err(|_| bad("invalid snapshot blob"))?;
            history.restore_local(&snapshot, text(request, "from")?, text(request, "into")?)?;
            Ok(Value::Null)
        }
        "clearSelectedText" => {
            history.clear_selected_text();
            Ok(Value::Null)
        }
        "invalidateContinuation" => {
            history.invalidate_continuation();
            Ok(Value::Null)
        }
        "close" => {
            history.close();
            Ok(Value::Null)
        }
        "showStored" => {
            let tasks = serde_json::from_value(request["tasks"].clone()).map_err(|_| bad("invalid tasks"))?;
            history.show_stored(tasks);
            Ok(Value::Null)
        }
        "leaveStore" => {
            let forget = request["forget"].as_bool().ok_or_else(|| bad("forget"))?;
            history.leave_store(request.get("event").filter(|event| !event.is_null()), forget);
            Ok(Value::Null)
        }
        "state" => Ok(Value::Null),
        "makeContinuation" => {
            match history.make_continuation(
                optional_text(request, "account")?,
                text(request, "target")?,
                now,
                exit_kind(request)?,
            ) {
                Some(made) => continuation_info(&made),
                None => Ok(Value::Null),
            }
        }
        "snapshot" => history.local_snapshot().map_or(Ok(Value::Null), snapshot_blob),
        "takeAttachment" => {
            Ok(history.take_received_attachment(text(request, "id")?).map_or(Value::Null, |b| json!(base64_encode(&b))))
        }
        _ => stateless(op, request),
    }
}

fn stateless(op: &str, request: &Value) -> Outcome {
    match op {
        "encodeReply" => {
            let mut reply =
                request.get("reply").filter(|reply| reply.is_object()).ok_or(Failure::InvalidRequest)?.clone();
            if !matches!(
                reply["type"].as_str(),
                Some(
                    "memory.history.page"
                        | "memory.history.stream"
                        | "memory.attachment.request"
                        | "memory.attachment.chunk"
                        | "memory.attachment.unavailable"
                )
            ) {
                return Err(Failure::InvalidRequest.into());
            }
            reply["event_id"] = text(request, "eventId")?.into();
            let encoded = reply.to_string();
            if encoded.len() > 65_536 {
                return Err(Failure::InvalidRequest.into());
            }
            Ok(Value::String(encoded))
        }
        "sessionFields" => {
            Ok(continuation(request)?.session_fields(optional_text(request, "account")?, text(request, "target")?)?)
        }
        "continuationSnapshot" => snapshot_blob(continuation(request)?.snapshot()),
        "checkpointFields" => {
            let revision = request.get("revision").and_then(Value::as_i64).ok_or_else(|| bad("revision"))?;
            Ok(session(request)?.checkpoint_fields(revision, optional_text(request, "lastUpdateId")?)?)
        }
        "makePages" => {
            let number = request.get("number").and_then(Value::as_i64).ok_or_else(|| bad("number"))?;
            let pages = make_pages(&user_texts(request)?, number)?;
            Ok(pages.iter().map(|page| json!(base64_encode(page))).collect())
        }
        "fixtureTranscript" => {
            let fixture = request.get("fixture").ok_or_else(|| bad("missing fixture"))?;
            super::fixture::transcript(fixture).map(Value::Array).map_err(Error::Bad)
        }
        _ => Err(bad(format!("unknown op {op} (or it needs a history handle)"))),
    }
}

/// Runs one request against `history` (or a stateless op when `None`).
/// `now` is the caller's wall clock in Unix seconds.
pub fn call(history: Option<&mut History>, request: &Value, now: f64) -> Value {
    let op = request.get("op").and_then(Value::as_str);
    let (outcome, state) = match (op, history) {
        (None, history) => (Err(bad("missing op")), history.map(|h| state(h))),
        (Some(op), Some(history)) => {
            let outcome = on_history(history, op, request, now);
            (outcome, Some(state(history)))
        }
        (Some(op), None) => (stateless(op, request), None),
    };
    let mut response = match outcome {
        Ok(value) => json!({ "ok": value }),
        Err(Error::Failure(failure)) => json!({ "error": failure.name() }),
        Err(Error::Bad(message)) => json!({ "error": "badRequest", "message": message }),
    };
    if let Some(state) = state {
        response["state"] = state;
    }
    response
}
