use serde_json::{Value, json};

use super::model::Writer;
use super::storage;
use super::{Action, Failure, Outcome, Restore, Store};
use crate::history::json::{self as j, Object};

type Reply = Result<Outcome, Failure>;

fn text<'a>(request: &'a Value, key: &str) -> Result<&'a str, Failure> {
    request[key].as_str().ok_or(Failure::BadRequest)
}

fn flag(request: &Value, key: &str) -> Result<bool, Failure> {
    request[key].as_bool().ok_or(Failure::BadRequest)
}

fn object<'a>(request: &'a Value, key: &str) -> Result<&'a Object, Failure> {
    request[key].as_object().ok_or(Failure::BadRequest)
}

fn value(value: Value) -> Reply {
    Ok(Outcome { value, ..Outcome::default() })
}

fn restore(request: &Value) -> Result<Restore, Failure> {
    text(request, "restore").and_then(|name| Restore::parse(name).ok_or(Failure::BadRequest))
}

fn run(store: &mut Store, request: &Value, now: f64) -> Reply {
    match text(request, "op")? {
        "load" => store.load(object(request, "rows")?).map(|()| Outcome::default()),
        "settle" => {
            let replies = store.settle(flag(request, "committed")?);
            Ok(Outcome { replies, ..Outcome::default() })
        }
        "begin" => {
            let writer = Writer {
                epoch: text(request, "epoch")?.to_owned(),
                pid: request["pid"].as_i64().ok_or(Failure::BadRequest)?,
                process: text(request, "process")?.to_owned(),
            };
            if let Some(enabled) = request["outbox"].as_bool() {
                store.set_outbox(enabled);
            }
            store.begin(writer, flag(request, "otherWriterAlive")?, now, text(request, "updateId")?)
        }
        "claim" => store.claim(flag(request, "allowResume")?, text(request, "sessionId")?, now),
        "offer" => store.offer(restore(request)?).and_then(value),
        "reject" => {
            let next = store.reject(text(request, "code")?, request["message"].as_str().unwrap_or_default());
            value(next.map_or(Value::Null, |restore| restore.name().into()))
        }
        "created" => store.created(object(request, "session")?, now),
        "touch" => store.touch(now),
        "receive" => store.receive(object(request, "event")?, text(request, "transferId")?, now),
        "stream" => {
            let (replies, more) = store.stream()?;
            Ok(Outcome { value: more.into(), replies, ..Outcome::default() })
        }
        "attachment" => {
            let bytes = request["data"].as_str().and_then(j::base64_decode);
            let replies = store.attachment(text(request, "transferId")?, text(request, "attachmentId")?, bytes.as_deref());
            Ok(Outcome { replies, ..Outcome::default() })
        }
        "forget" => {
            store.forget();
            Ok(Outcome::default())
        }
        "kept" => value(store.kept(object(request, "fields")?).into()),
        "submit" => store.submit(text(request, "id")?, text(request, "text")?),
        "unsent" => value(store.take_unsent()),
        "intend" => {
            let action = match text(request, "action")? {
                "resume" => Action::Resume,
                "dismiss" => Action::Dismiss,
                _ => return Err(Failure::BadRequest),
            };
            let ids = request["taskIds"].as_array().ok_or(Failure::BadRequest)?;
            let ids = ids.iter().map(Value::as_i64).collect::<Option<_>>().ok_or(Failure::BadRequest)?;
            store.intend(text(request, "id")?, action, ids)
        }
        "accept" => store.accept(text(request, "id")?),
        "refused" => store.refused(text(request, "id")?),
        "withdraw" => store.withdraw(request["id"].as_str()),
        "pending" => value(store.pending(request["limit"].as_u64().unwrap_or(u64::MAX) as usize)),
        "clearShared" => store.clear_shared(flag(request, "otherWriterAlive")?, text(request, "updateId")?),
        "end" => store.end(flag(request, "forgetSession")?, !request["keepPending"].is_null() && flag(request, "keepPending")?),
        "state" => Ok(Outcome::default()),
        _ => Err(Failure::BadRequest),
    }
}

fn stateless(request: &Value) -> Result<Value, Failure> {
    match text(request, "op")? {
        "storage" => storage::contract(text(request, "account")?, text(request, "target")?),
        "forget" => Ok(storage::forget()),
        _ => Err(Failure::BadRequest),
    }
}

pub fn call(store: Option<&mut Store>, request: &Value, now: f64) -> Value {
    let Some(store) = store else {
        return match stateless(request) {
            Ok(value) => json!({"ok": value}),
            Err(failure) => json!({"error": failure.name()}),
        };
    };
    let mut response = match run(store, request, now) {
        Ok(outcome) => json!({"ok": outcome.value, "replies": outcome.replies,
            "persist": outcome.persist.map(|persist| persist.encode()), "settles": store.awaiting()}),
        Err(failure) => json!({"error": failure.name(), "replies": store.take_refusal()}),
    };
    response["state"] = store.state();
    response
}
