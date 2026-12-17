use std::net::{Ipv4Addr, Ipv6Addr};

use serde_json::{Value, json};

use crate::commands::command::valid_id;

const OFFICIAL: &str = "https://chatgpt.com/realtime/sd";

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

pub(super) fn handshake(request: &Value) -> super::Reply {
    let event = &request["event"];
    Ok(match classify(event, &request["expectedSessionId"])? {
        Event::Created(id) => json!({"kind": "created", "sessionId": id}),
        Event::Mismatch => json!({"kind": "mismatch"}),
        Event::Closed => json!({"kind": "closed"}),
        Event::Failure => json!({
            "kind": "failure", "code": event["error"]["code"].as_str(), "message": event["error"]["message"].as_str()
        }),
        _ => json!({"kind": "other"}),
    })
}

pub(super) fn server_failure(event: &Value, listening: bool) -> Value {
    let error = &event["error"];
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
            | "session_expired"),
        ) => json!(known),
        Some(_) => json!("other"),
        None => Value::Null,
    };
    let message = error["message"].as_str().filter(|text| !text.trim().is_empty());
    let transient = match code {
        Some("service_unavailable" | "temporarily_unavailable" | "service_temporarily_unavailable" | "overloaded") => {
            true
        }
        None | Some("server_error" | "internal_error" | "internal_server_error" | "unknown_error") => {
            message.map(str::trim) == Some("The service is temporarily unavailable. Please try again shortly.")
        }
        _ => false,
    };
    let reconnect_voice =
        listening && transient && matches!(category, None | Some("server_error" | "service_unavailable"));
    let identifier = error["code"].as_str().filter(|text| {
        !text.is_empty()
            && text.len() <= 64
            && text.bytes().all(|byte| byte.is_ascii_alphanumeric() || b"_.-".contains(&byte))
    });
    let detail = message.unwrap_or_else(|| crate::ui::copy::lookup("notice.sessionError").unwrap());
    let notice = match identifier {
        Some(code) => format!("SD · {code} · {detail}"),
        None => format!("SD · {detail}"),
    };
    json!({"notice":notice, "logCode":diagnostic(code), "logType":diagnostic(category), "reconnectVoice":reconnect_voice})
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

pub(super) fn text(request: &Value) -> super::Reply {
    let text = request["text"].as_str().ok_or("badRequest")?;
    if text.len() > 8192 {
        return Err("textTooLong");
    }
    Ok(json!({"type":"input.text.append", "source":"typed", "text":text}))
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
