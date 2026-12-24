//! JSON request/response surface of [`SessionInfo`], [`offer`] and [`Nack`],
//! used by the C ABI (`skydive_session_call`, `skydive_nack_call`) and the
//! fixture runner. A request is `{"op": name, ...fields}`; the response is
//! `{"ok": value}` or `{"error": name}` (plus `"message"` for malformed
//! requests).
//!
//! Session handle (`skydive_session_call`), every response carries `"state"`
//!
//! | op | fields | ok |
//! |---|---|---|
//! | `observe` | `event` | the reply event to send, or `null`; errors `invalidIdentifier` |
//! | `state` | | `null` |
//!
//! NACK handle (`skydive_nack_call`); times are integer nanoseconds relative
//! to the capture origin, `null` for an invalid host time:
//!
//! | op | fields | ok |
//! |---|---|---|
//! | `record` | `activity` (`pointer` \| `keyboard` \| `click`), `time`, `quiet`? = 0 | `null` |
//! | `beforeFrame` | `capturedAt`, `heldModifiers`? (array of names) | `null` (no valid time) or `{observation, event, advertised}`; `event` is the `computer.input.nack` to send or `null` |
//! | `sent` | `advertised` (from `beforeFrame`) | `null` |
//! | `didSubmit` | `observation`, `cleaningUp`? (activities), `buttonsDown`? | `null` |
//! | `reset` | | `null` |

use serde_json::{Map, Value, json};

use crate::nack::{Activity, Nack, Observation};
use crate::session_context::{describe, with_guidance};
use crate::session_info::{OfferOptions, OfferPlatform, Platform, SessionInfo, account_id, offer, user_id};
use crate::settings::store::REASONING;

fn bad(message: impl Into<String>) -> Value {
    json!({"error": "badRequest", "message": message.into()})
}

fn flag(request: &Value, key: &str, default: bool) -> Result<bool, Value> {
    match request.get(key) {
        None | Some(Value::Null) => Ok(default),
        Some(Value::Bool(value)) => Ok(*value),
        Some(_) => Err(bad(format!("{key} must be a boolean"))),
    }
}

fn object(request: &Value, key: &str) -> Result<Option<Map<String, Value>>, Value> {
    match request.get(key) {
        None | Some(Value::Null) => Ok(None),
        Some(Value::Object(value)) => Ok(Some(value.clone())),
        Some(_) => Err(bad(format!("{key} must be an object"))),
    }
}

fn optional<'a>(request: &'a Value, key: &str) -> Result<&'a str, Value> {
    match request.get(key) {
        None | Some(Value::Null) => Ok(""),
        Some(value) => value.as_str().ok_or_else(|| bad(format!("{key} must be a string"))),
    }
}

fn offer_request(request: &Value) -> Result<Value, Value> {
    let platform = match request["platform"].as_str() {
        Some("linux") => OfferPlatform::LinuxView,
        name => name.and_then(Platform::parse).map(OfferPlatform::Desktop)
            .ok_or_else(|| bad("platform must be macos, windows or linux"))?,
    };
    let sdp = request.get("sdp").and_then(Value::as_str).ok_or_else(|| bad("sdp must be a string"))?;
    let reasoning = match request.get("reasoning") {
        None | Some(Value::Null) => "medium",
        Some(Value::String(value)) if REASONING.contains(&value.as_str()) => value,
        Some(_) => return Err(bad("reasoning must be low, medium, high, xhigh or max")),
    };
    let lettered = match request.get("tools") {
        None | Some(Value::Null) => true,
        Some(Value::Array(tools)) => tools.iter().any(|tool| tool == "text1"),
        Some(_) => return Err(bad("tools must be an array")),
    };
    let screen = object(request, "screen")?.and_then(|screen| describe(&screen.into(), lettered)).unwrap_or_default();
    let context = with_guidance(screen, optional(request, "customInstructions")?, optional(request, "saveFolder")?);
    let options = OfferOptions {
        platform,
        sdp: sdp.to_owned(),
        reasoning: reasoning.to_owned(),
        ink: flag(request, "ink", true)?,
        minimal: flag(request, "minimal", false)?,
        resume: object(request, "resume")?.unwrap_or_default(),
        context,
        reserving: flag(request, "reserving", false)?,
    };
    Ok(match offer(&options) {
        Ok(value) => json!({"ok": value}),
        Err(name) => json!({"error": name}),
    })
}

fn prune_latency_logs(request: &Value) -> Result<Value, Value> {
    const WEEK_MS: u64 = 7 * 24 * 60 * 60 * 1000;
    let mut available: u64 = 100 * 1024 * 1024;
    let now = request["nowMs"].as_u64().ok_or_else(|| bad("invalid nowMs"))?;
    let logs = request["logs"].as_array().ok_or_else(|| bad("invalid logs"))?;
    let mut entries = Vec::with_capacity(logs.len());
    for (index, log) in logs.iter().enumerate() {
        let modified = log["modifiedMs"].as_u64().ok_or_else(|| bad("invalid modifiedMs"))?;
        let bytes = log["bytes"].as_u64().ok_or_else(|| bad("invalid bytes"))?;
        entries.push((modified, index, bytes));
    }
    entries.sort_unstable();
    let mut remove = Vec::new();
    for (modified, index, bytes) in entries.into_iter().rev() {
        if now.saturating_sub(modified) > WEEK_MS || bytes > available {
            remove.push(index);
        } else {
            available -= bytes;
        }
    }
    remove.reverse();
    Ok(json!({"ok": remove}))
}

/// One session request. `handle` is `None` for the stateless ops.
pub fn session_call(handle: Option<&mut SessionInfo>, request: &Value) -> Value {
    let op = request.get("op").and_then(Value::as_str).unwrap_or("");
    let Some(info) = handle else {
        return match op {
            "pruneLatencyLogs" => prune_latency_logs(request).unwrap_or_else(|error| error),
            "offer" => offer_request(request).unwrap_or_else(|error| error),
            "login" => match (request["authMethod"].as_str(), request["authToken"].as_str()) {
                (Some("chatgpt"), Some(token)) if !token.trim().is_empty() => json!({"ok": account_id(token)}),
                (Some("apikey"), _) => json!({"error": "apiKey"}),
                _ => json!({"error": "signedOut"}),
            },
            "account" => match request.get("token") {
                Some(Value::String(token)) => json!({"ok": account_id(token)}),
                _ => bad("token must be a string"),
            },
            "user" => match request["token"].as_str() {
                Some(token) => json!({"ok": user_id(token)}),
                None => bad("token must be a string"),
            },
            _ => bad(format!("unknown stateless op {op:?}")),
        };
    };
    let mut response = match op {
        "observe" => match request.get("event") {
            Some(Value::Object(event)) => match info.observe(event) {
                Ok(reply) => json!({"ok": reply}),
                Err(failure) => json!({"error": failure.name()}),
            },
            _ => bad("event must be an object"),
        },
        "state" => json!({"ok": null}),
        _ => bad(format!("unknown op {op:?}")),
    };
    response["state"] = info.state();
    response
}

/// `null` (an invalid host time) or an integer.
fn time(request: &Value, key: &str) -> Result<Option<i64>, Value> {
    match request.get(key) {
        None | Some(Value::Null) => Ok(None),
        Some(value) => {
            value.as_i64().map(Some).ok_or_else(|| bad(format!("{key} must be integer nanoseconds or null")))
        }
    }
}

fn activity(value: &Value) -> Result<Activity, Value> {
    value.as_str().and_then(Activity::parse).ok_or_else(|| bad("activity must be pointer, keyboard or click"))
}

fn advertised_json(advertised: &[Option<i64>; 3]) -> Value {
    let mut object = Map::new();
    for activity in Activity::ALL {
        if let Some(latest) = advertised[activity as usize] {
            object.insert(activity.name().into(), latest.into());
        }
    }
    object.into()
}

fn nack_request(nack: &mut Nack, request: &Value) -> Result<Value, Value> {
    match request.get("op").and_then(Value::as_str).unwrap_or("") {
        "record" => {
            let activity = activity(request.get("activity").unwrap_or(&Value::Null))?;
            let at = time(request, "time")?;
            let quiet = match request.get("quiet") {
                None => Some(0),
                Some(_) => time(request, "quiet")?,
            };
            if let (Some(at), Some(quiet)) = (at, quiet) {
                nack.record(activity, at, quiet);
            }
            Ok(Value::Null)
        }
        "beforeFrame" => {
            let held = match request.get("heldModifiers") {
                None | Some(Value::Null) => None,
                Some(Value::Array(names)) if names.iter().all(Value::is_string) => Some(names.as_slice()),
                Some(_) => return Err(bad("heldModifiers must be an array of strings or null")),
            };
            let Some(captured_at) = time(request, "capturedAt")? else { return Ok(Value::Null) };
            let (observation, pending) = nack.before_frame(captured_at, held);
            Ok(json!({
                "observation": observation.to_json(),
                "event": pending.as_ref().map(|p| p.event.clone()),
                "advertised": pending.as_ref().map(|p| advertised_json(&p.advertised)),
            }))
        }
        "sent" => {
            let fields = request
                .get("advertised")
                .and_then(Value::as_object)
                .ok_or_else(|| bad("advertised must be an object"))?;
            let mut advertised = [None; 3];
            for (name, latest) in fields {
                let activity = activity(&Value::String(name.clone()))?;
                advertised[activity as usize] =
                    Some(latest.as_i64().ok_or_else(|| bad("advertised times are integers"))?);
            }
            nack.sent(&advertised);
            Ok(Value::Null)
        }
        "didSubmit" => {
            let observation =
                request.get("observation").and_then(Observation::parse).ok_or_else(|| bad("invalid observation"))?;
            let cleaning_up = match request.get("cleaningUp") {
                None | Some(Value::Null) => Vec::new(),
                Some(Value::Array(names)) => names.iter().map(activity).collect::<Result<_, _>>()?,
                Some(_) => return Err(bad("cleaningUp must be an array")),
            };
            nack.did_submit(&observation, &cleaning_up, flag(request, "buttonsDown", false)?);
            Ok(Value::Null)
        }
        "reset" => {
            nack.reset();
            Ok(Value::Null)
        }
        op => Err(bad(format!("unknown op {op:?}"))),
    }
}

/// One NACK request on a live tracker.
pub fn nack_call(handle: Option<&mut Nack>, request: &Value) -> Value {
    let Some(nack) = handle else { return bad("the NACK ops need a handle") };
    match nack_request(nack, request) {
        Ok(value) => json!({"ok": value}),
        Err(error) => error,
    }
}
