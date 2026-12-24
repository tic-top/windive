use std::net::{Ipv4Addr, Ipv6Addr};

use serde_json::{Value, json};

use crate::commands::command::valid_id;
use crate::reservation;
use crate::ui::{copy, issues};

const OFFICIAL: &str = "https://chatgpt.com/realtime/sd";
const ANSWER_BYTES: usize = 1024 * 1024;
const EVENT_BYTES: u64 = 65_536;
const GATEWAY_FAILED: &str = "gateway_error";

#[derive(Clone, Copy)]
pub(super) enum Event<'a> {
    Created(&'a str),
    Mismatch,
    Closed,
    Failure,
    Commands,
    Safety,
    Inspect,
    Label,
    Accepted,
    Tasks,
    HistoryRequest,
    Other,
}

pub(super) fn classify<'a>(event: &'a Value, expected: &Value) -> Result<Event<'a>, &'static str> {
    Ok(match event["type"].as_str().ok_or("badRequest")? {
        "session.created" => match crate::history::json::session_id(event["session"].get("id"), Some(expected)) {
            Some(id) => Event::Created(id),
            None => Event::Mismatch,
        },
        "session.closed" => Event::Closed,
        "error" => Event::Failure,
        "computer.commands" => Event::Commands,
        "computer.safety.started" | "computer.safety.finished" => Event::Safety,
        "computer.inspect.started" | "telemetry.frame" => Event::Inspect,
        "computer.label.updated" => Event::Label,
        "input.accepted" => Event::Accepted,
        "memory.update" | "memory.attachment.chunk" | "memory.attachment.unavailable" => Event::Tasks,
        "memory.history.request" => Event::HistoryRequest,
        _ => Event::Other,
    })
}

pub(super) fn event_fault(request: &Value) -> super::Reply {
    let bytes = request["bytes"].as_u64().ok_or("badRequest")?;
    let [json, typed] = [&request["json"], &request["typed"]].map(Value::as_bool);
    let (json, typed) = (json.ok_or("badRequest")?, typed.ok_or("badRequest")?);
    let notice = match (json, typed) {
        _ if bytes > EVENT_BYTES => "notice.eventTooLarge",
        (false, _) => "notice.eventNotJson",
        (true, false) => "notice.eventNotUnderstood",
        (true, true) => return Ok(json!({"notice": null})),
    };
    Ok(json!({"notice": copy::text(notice, &[])}))
}

pub(super) fn handshake(request: &Value) -> super::Reply {
    let event = &request["event"];
    Ok(match classify(event, &request["expectedSessionId"])? {
        Event::Created(id) => json!({"kind": "created", "sessionId": id}),
        Event::Mismatch => json!({"kind": "mismatch"}),
        Event::Closed => json!({"kind": "closed"}),
        Event::Failure => {
            json!({"kind": "failure", "failure": server_failure(&event["error"], Verdict::Startup, false)})
        }
        _ => json!({"kind": "other"}),
    })
}

#[derive(Clone, Copy, Debug, PartialEq)]
pub(super) enum Verdict {
    Startup,
    Plain,
    Continue,
    Refused,
}

pub(super) fn running_error(error: &Value, official: bool, pending: bool, stored: bool) -> Verdict {
    let optional = |key: &str| error[key].is_null() || error[key].is_string();
    let decodes = error["code"].is_string()
        && error["message"].is_string()
        && optional("type")
        && optional("client_event_id");
    match error["code"].as_str() {
        Some("input_too_large") if (pending || stored) && decodes => Verdict::Refused,
        Some("input_too_large") => Verdict::Plain,
        Some("rate_limit_exceeded") if official => Verdict::Startup,
        _ if super::reconnect::model_stuck(error) => Verdict::Startup,
        Some(
            "forbidden"
            | "state_resync_required"
            | "history_unavailable"
            | "history_store_unavailable"
            | "history_writer_fenced"
            | "history_checkpoint_failed",
        ) => Verdict::Startup,
        Some("task_state_conflict" | GATEWAY_FAILED) => Verdict::Plain,
        _ if decodes && super::reconnect::service_busy(error) => Verdict::Continue,
        _ if pending || !decodes => Verdict::Plain,
        _ => Verdict::Continue,
    }
}

pub(crate) fn server_issue(code: &str, kind: Option<&str>) -> Option<&'static str> {
    Some(match code {
        GATEWAY_FAILED if kind == Some("model_stuck") => return None,
        "forbidden" => "accessDenied",
        "model_not_found" => "modelUnavailable",
        "state_resync_required"
        | "history_unavailable"
        | "history_already_started"
        | "history_writer_fenced"
        | "history_checkpoint_failed"
        | "history_store_unavailable" => "historyUnavailable",
        _ => "serviceUnavailable",
    })
}

pub(super) fn startup() -> Value {
    json!({
        "preparedSeconds": 8, "candidateSeconds": 8, "exchangeSeconds": 20, "channelSeconds": 8, "createdSeconds": 20,
        "answerBytes": ANSWER_BYTES, "reservation": reservation::ENABLED,
        "reservedChannelSeconds": reservation::CHANNEL_SECONDS,
        "approvalId": crate::ui::denial::APPROVAL_ID,
    })
}

pub(super) fn answer(request: &Value) -> super::Reply {
    if request.get("status") == Some(&Value::Null) {
        return Ok(rejected("notice.connectionFailed", "timeout".into(), false));
    }
    let status = request["status"].as_u64().ok_or("badRequest")?;
    let official = request["official"].as_bool().ok_or("badRequest")?;
    let body: Value = request["body"]
        .as_str()
        .filter(|body| body.len() <= ANSWER_BYTES)
        .and_then(|body| serde_json::from_str(body).ok())
        .unwrap_or_default();
    if if official { status == 201 } else { (200..300).contains(&status) } {
        let id = body["session"]["id"].as_str().filter(|id| !id.is_empty());
        let transport = &body["transport"];
        let sdp = transport["sdp"].as_str().filter(|sdp| transport["type"] == "webrtc" && sdp.starts_with("v=0"));
        return Ok(match (id, sdp) {
            (Some(id), Some(sdp)) => json!({"sessionId": id, "sdp": sdp, "failure": null, "event": null, "channelAuth": false}),
            _ => rejected("notice.invalidAnswer", "invalid_answer".into(), false),
        });
    }
    let error = &body["error"];
    let code = error["code"].as_str();
    if status == 401 || status == 403 && code != Some("forbidden") {
        return Ok(rejected("notice.connectionUnverified", format!("http_{status}"), true));
    }
    if code.is_none() {
        return Ok(rejected("notice.connectionFailed", format!("http_{status}"), false));
    }
    let failure = server_failure(error, Verdict::Startup, false);
    let event = json!({"type": "error", "error": error});
    Ok(json!({"sessionId": null, "sdp": null, "failure": failure, "event": event, "channelAuth": false}))
}

fn rejected(notice: &str, code: String, channel_auth: bool) -> Value {
    let failure = json!({"notice": copy::lookup(notice), "logCode": code, "logType": null});
    json!({"sessionId": null, "sdp": null, "failure": failure, "event": null, "channelAuth": channel_auth})
}

pub(super) fn server_failure(error: &Value, verdict: Verdict, ready: bool) -> Value {
    fn field(value: &Value) -> Option<&str> {
        (!value.is_null()).then(|| value.as_str().unwrap_or("other"))
    }
    let code = field(&error["code"]);
    let category = field(&error["type"]);
    let diagnostic = |field: Option<&str>| match field {
        Some(
            known @ ("server_error"
            | "internal_error"
            | "internal_server_error"
            | "service_unavailable"
            | "temporarily_unavailable"
            | "service_temporarily_unavailable"
            | "overloaded"
            | "timeout"
            | "rate_limit_exceeded"
            | "rate_limit_error"
            | "insufficient_quota"
            | "usage_limit_reached"
            | "invalid_request_error"
            | "invalid_request"
            | "invalid_api_key"
            | "unauthorized"
            | "forbidden"
            | "authentication_error"
            | "permission_denied"
            | "permission_error"
            | "session_expired"
            | "service_unavailable_error"
            | "model_busy"
            | "model_not_found"
            | "main_dot_unavailable"
            | "main_dot_recap_unavailable"
            | "state_resync_required"
            | "task_state_conflict"
            | "history_unavailable"
            | "history_already_started"
            | "history_writer_fenced"
            | "history_checkpoint_failed"
            | "history_store_unavailable"
            | "invalid_session"
            | "gateway_error"
            | "model_stuck"),
        ) => json!(known),
        Some(_) => json!("other"),
        None => Value::Null,
    };
    let notice = match error["code"].as_str().filter(|_| verdict != Verdict::Plain) {
        _ if super::reconnect::model_stuck(error) => copy::lookup("notice.modelStuck"),
        Some(code) => server_issue(code, category).and_then(issues::title),
        None if ready => copy::lookup("notice.connectionLost"),
        None => copy::lookup("notice.connectionFailed"),
    };
    json!({
        "notice": notice, "logCode": diagnostic(code), "logType": diagnostic(category),
    })
}

fn host_is_loopback(authority: &str) -> Option<bool> {
    let (loopback, suffix) = if let Some(bracketed) = authority.strip_prefix('[') {
        let (host, suffix) = bracketed.split_once(']')?;
        (host.parse::<Ipv6Addr>().ok()?.is_loopback(), suffix)
    } else {
        let (host, suffix) = authority.split_at(authority.find(':').unwrap_or(authority.len()));
        let loopback = if let Ok(ip) = host.parse::<Ipv4Addr>() {
            ip.is_loopback()
        } else {
            let name = host.strip_suffix('.').unwrap_or(host);
            if name.len() > 253 || name.bytes().all(|byte| byte.is_ascii_digit() || byte == b'.') {
                return None;
            }
            for label in name.split('.') {
                if !(1..=63).contains(&label.len())
                    || label.starts_with('-')
                    || label.ends_with('-')
                    || !label.bytes().all(|byte| byte.is_ascii_alphanumeric() || byte == b'-')
                {
                    return None;
                }
            }
            host.eq_ignore_ascii_case("localhost")
        };
        (loopback, suffix)
    };
    if !suffix.is_empty() {
        let port = suffix.strip_prefix(':')?;
        if !port.bytes().all(|byte| byte.is_ascii_digit()) || port.parse::<u16>().ok()? == 0 {
            return None;
        }
    }
    Some(loopback)
}

pub(super) fn endpoint(signal: &str) -> Result<Value, &'static str> {
    if signal.is_empty() || signal == OFFICIAL {
        return Ok(json!({"url": OFFICIAL, "official": true}));
    }
    let invalid = "invalidEndpoint";
    let (scheme, rest) = signal.split_once("://").ok_or(invalid)?;
    let (authority, path) = rest.split_at(rest.find(['/', '?']).unwrap_or(rest.len()));
    let loopback = host_is_loopback(authority).ok_or(invalid)?;
    if !(scheme.eq_ignore_ascii_case("https") || scheme.eq_ignore_ascii_case("http") && loopback) {
        return Err(invalid);
    }
    let mut bytes = path.bytes();
    while let Some(byte) = bytes.next() {
        if byte == b'%' {
            if !(0..2).all(|_| bytes.next().is_some_and(|digit| digit.is_ascii_hexdigit())) {
                return Err(invalid);
            }
        } else if !byte.is_ascii_alphanumeric() && !b"-._~!$&'()*+,;=:@/?".contains(&byte) {
            return Err(invalid);
        }
    }
    Ok(json!({"url": signal, "official": false}))
}

pub(crate) const TEXT_LIMIT: usize = 8192;

pub(super) fn text(request: &Value) -> super::Reply {
    let text = request["text"].as_str().ok_or("badRequest")?;
    if text.len() > TEXT_LIMIT {
        return Err("textTooLong");
    }
    let feedback = match request.get("feedback") {
        None | Some(Value::Null) => String::new(),
        Some(Value::Array(items)) => items
            .iter()
            .map(|item| item.as_str().map(|item| format!("{item}\n\n")))
            .collect::<Option<String>>()
            .ok_or("badRequest")?,
        Some(_) => return Err("badRequest"),
    };
    let sent = if feedback.len() + text.len() > TEXT_LIMIT { text.to_owned() } else { feedback + text };
    let mut event = json!({"type":"input.text.append", "source":"typed", "text":sent});
    match request.get("submissionId") {
        None | Some(Value::Null) => (),
        Some(Value::String(id)) if valid_id(id) => event["submission_id"] = json!(id),
        Some(_) => return Err("badRequest"),
    }
    Ok(event)
}

pub(super) fn result(request: &Value) -> Result<Value, &'static str> {
    let id = request["id"].as_str().filter(|id| valid_id(id)).ok_or("badRequest")?;
    let held =
        request["heldModifiers"].as_array().filter(|items| items.iter().all(Value::is_string)).ok_or("badRequest")?;
    let status = request["status"].as_str().ok_or("badRequest")?;
    let mut receipt = json!({"command_id": id, "status": status});
    match status {
        "succeeded" => {
            let timestamp = &request["timestamp"];
            if !timestamp.is_number() || !request["code"].is_null() {
                return Err("badRequest");
            }
            receipt["timestamp"] = timestamp.clone();
            if !request["output"].is_null() {
                receipt["output"] = request["output"].clone();
            }
        }
        "skipped" | "failed" | "interrupted" => {
            receipt["code"] = request["code"].as_str().filter(|code| !code.is_empty()).ok_or("badRequest")?.into();
        }
        _ => return Err("badRequest"),
    }
    Ok(json!({"type": "computer.command.results", "results": [receipt], "held_modifiers": held}))
}

#[derive(Clone, Copy, PartialEq, serde::Serialize)]
#[serde(rename_all = "camelCase")]
pub(super) enum Action {
    Stop,
    Hangup,
    Task,
    Release,
    Review,
    CancelReview,
    Inspect,
    Input,
}

#[derive(Clone, Copy, serde::Serialize)]
#[serde(rename_all = "camelCase")]
pub(super) struct Policy {
    pub action: Action,
    #[serde(flatten)]
    frame: crate::commands::api::FramePolicy,
    return_pointer: bool,
    release_target: bool,
    pub wait_for_change: bool,
}

pub(super) fn command(kind: &str) -> Policy {
    let action = match kind {
        "computer.stop" => Action::Stop,
        "computer.hangup" => Action::Hangup,
        "computer.task.activate" | "computer.task.dismiss" | "computer.task.finish" => Action::Task,
        "computer.release" => Action::Release,
        "computer.confirm" => Action::Review,
        "computer.confirm.cancel" => Action::CancelReview,
        "computer.inspect" => Action::Inspect,
        _ => Action::Input,
    };
    let release_target = matches!(kind, "computer.click" | "computer.drag");
    let wait_for_change = release_target
        || matches!(
            kind,
            "computer.scroll"
                | "computer.press"
                | "computer.hotkey"
                | "computer.type"
                | "computer.text"
                | "computer.hold"
        );
    Policy {
        action,
        frame: crate::commands::api::frame_policy(kind),
        return_pointer: release_target || matches!(kind, "computer.move" | "computer.scroll"),
        release_target,
        wait_for_change,
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::application::{Application, call};

    #[test]
    fn handshake_checks_the_answer_before_binding() {
        let connect = || {
            let mut app = Application::default();
            let start = json!({"version":1,"op":"start","voice":true});
            assert_eq!(call(Some(&mut app), &start)["ok"]["connection"], "connecting");
            app
        };
        let mut request = json!({"version":1,"op":"server","generation":1,"expectedSessionId":"one"});
        request["event"] = json!({"type":"computer.commands"});
        assert_eq!(call(Some(&mut connect()), &request)["error"], "unverifiedSession");
        for id in [json!(null), json!(123), json!(""), json!("two")] {
            request["event"] = json!({"type":"session.created","session":{"id":id}});
            assert_eq!(call(Some(&mut connect()), &request)["error"], "sessionMismatch");
        }
        request["event"] = json!({"type":"session.created","session":{"id":"one"}});
        request["expectedSessionId"] = Value::Null;
        assert_eq!(call(Some(&mut connect()), &request)["error"], "sessionMismatch");
        request["expectedSessionId"] = json!("one");
        let mut app = connect();
        assert_eq!(call(Some(&mut app), &request)["ok"]["effects"], json!(["bind", "observe", "history", "ready"]));
        assert_eq!(call(Some(&mut app), &request)["error"], "duplicateSession");
    }

    #[test]
    fn invalid_handshake_cannot_bind_without_a_session_id() {
        let mut app = Application::default();
        call(Some(&mut app), &json!({"version":1,"op":"start","voice":false}));
        let request = json!({"version":1,"op":"server","generation":1,"event":{"type":"session.created"}});
        assert_eq!(call(Some(&mut app), &request)["error"], "sessionMismatch");
        let mut handshake = json!({"version":1,"op":"handshake","event":{"type":42}});
        assert_eq!(call(None, &handshake)["error"], "badRequest");
        handshake["event"] = json!({"type":"session.created","session":{"id":"one"}});
        assert_eq!(call(None, &handshake)["ok"]["kind"], "mismatch");
    }

    #[test]
    fn text_limit_counts_utf8_bytes() {
        let limit = "字".repeat(2730) + "ab";
        assert!(text(&json!({"text":limit})).is_ok());
        assert_eq!(text(&json!({"text":limit + "c"})), Err("textTooLong"));
    }

    #[test]
    fn text_starts_with_command_feedback_when_it_fits() {
        let sent = |request: Value| text(&request).unwrap()["text"].clone();
        assert_eq!(sent(json!({"text":"a","feedback":[]})), "a");
        assert_eq!(sent(json!({"text":"a","feedback":["Cleared.", "Paused."]})), "Cleared.\n\nPaused.\n\na");
        let full = "b".repeat(8190);
        assert_eq!(sent(json!({"text":full,"feedback":["Cleared."]})), full);
        assert_eq!(text(&json!({"text":"a","feedback":[1]})), Err("badRequest"));
    }

    #[test]
    fn text_carries_an_optional_submission_id_beside_the_text() {
        assert_eq!(text(&json!({"text":"a"})).unwrap().get("submission_id"), None);
        assert_eq!(text(&json!({"text":"a","submissionId":null})).unwrap().get("submission_id"), None);
        assert_eq!(text(&json!({"text":"a","submissionId":"s1"})).unwrap()["submission_id"], "s1");
        for id in [json!(""), json!(" "), json!(1)] {
            assert_eq!(text(&json!({"text":"a","submissionId":id})), Err("badRequest"));
        }
    }

    #[test]
    fn invalid_signal_never_falls_back() {
        for signal in [
            " ",
            "ftp://localhost",
            "https:///realtime/sd",
            "http://127.0.0.1.example.com",
            "http://[::2]",
            "http://127.1",
            "http://localhost:0",
            "http://localhost:65536",
            "https://host:",
            "https://@host",
            "https://user:pass@host",
            "https://host/#",
            "http://localhost\\@example.org",
            "https://host/%xx",
            "https://host/%",
            "https://host/path with spaces",
            "https://a..b",
            "https://[::1]other",
            "http://[::1",
        ] {
            assert_eq!(endpoint(signal), Err("invalidEndpoint"), "{signal}");
        }
    }

    #[test]
    fn official_is_exact() {
        for signal in [
            "https://CHATGPT.com/realtime/sd",
            "https://chatgpt.com:443/realtime/sd",
            "https://chatgpt.com/realtime/sd/",
        ] {
            assert_eq!(endpoint(signal).unwrap()["official"], false);
        }
    }

    #[test]
    fn result_requires_a_known_status_and_matching_fields() {
        let request = json!({"id": "a", "status": "succeeded", "timestamp": 1.25, "heldModifiers": []});
        for (key, value) in [
            ("id", json!(" ")),
            ("status", json!("unknown")),
            ("timestamp", Value::Null),
            ("status", json!("failed")),
            ("heldModifiers", json!([1])),
            ("code", json!("unsupported")),
        ] {
            let mut invalid = request.clone();
            invalid[key] = value;
            assert_eq!(result(&invalid), Err("badRequest"));
        }
    }

    #[test]
    fn command_policy() {
        for (name, action) in [
            ("stop", "stop"),
            ("hangup", "hangup"),
            ("task.activate", "task"),
            ("task.dismiss", "task"),
            ("task.finish", "task"),
            ("release", "release"),
            ("confirm", "review"),
            ("confirm.cancel", "cancelReview"),
            ("inspect", "inspect"),
            ("wait", "input"),
            ("sleep", "input"),
            ("unknown", "input"),
        ] {
            assert_eq!(
                json!(command(&format!("computer.{name}"))),
                json!({
                    "action": action, "releaseTarget": false, "returnPointer": false, "waitForChange": false,
                    "needsFrame": !matches!(name, "stop" | "hangup" | "release" | "confirm.cancel" | "task.finish"),
                    "requireRecordedFrame": name == "confirm",
                })
            );
        }
        for name in ["click", "drag", "scroll", "move", "press", "hotkey", "type", "text", "hold"] {
            let policy = json!(command(&format!("computer.{name}")));
            assert_eq!(policy["action"], "input");
            assert_eq!(policy["needsFrame"], true);
            assert_eq!(policy["requireRecordedFrame"], false);
            assert_eq!(policy["releaseTarget"], matches!(name, "click" | "drag"));
            assert_eq!(policy["returnPointer"], matches!(name, "click" | "drag" | "scroll" | "move"));
            assert_eq!(policy["waitForChange"], name != "move");
        }
    }
}
