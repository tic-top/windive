use serde_json::{Value, json};

use super::{Command, Session};

#[derive(Clone, Copy, Debug, PartialEq)]
pub enum Reason {
    Execution,
    CanvasLimit,
    StaleFrame,
    MissingFrame,
}

impl Reason {
    pub fn parse(name: &str) -> Option<Self> {
        Some(match name {
            "execution" => Self::Execution,
            "canvasLimit" => Self::CanvasLimit,
            "staleFrame" => Self::StaleFrame,
            "missingFrame" => Self::MissingFrame,
            _ => return None,
        })
    }

    fn result(self) -> (&'static str, Option<&'static str>) {
        match self {
            Self::Execution => ("failed", Some("execution_failed")),
            Self::CanvasLimit => ("failed", Some("too_many_canvases")),
            Self::StaleFrame => ("skipped", Some("stale_context")),
            Self::MissingFrame => ("succeeded", None),
        }
    }

    fn notice(self) -> Option<&'static str> {
        match self {
            Self::CanvasLimit => Some("failure.canvasLimit"),
            Self::MissingFrame => Some("failure.missingFrame"),
            Self::Execution | Self::StaleFrame => None,
        }
    }
}

pub(super) fn dropped_entry(entry: &Command, code: &str) -> Value {
    let status = if entry.is("computer.confirm") { "interrupted" } else { "skipped" };
    json!({"command": entry.to_json(), "status": status, "code": code})
}

pub fn settle(session: &mut Session, command: &Command, reason: Reason, reviewed: bool, now_ntp: i64) -> Value {
    let confirming = reviewed || command.is("computer.confirm");
    let needs_new_frame = confirming || matches!(reason, Reason::Execution | Reason::MissingFrame);
    let loses_target = reason == Reason::StaleFrame && command.is("computer.move");
    let (status, code) = match reason {
        Reason::MissingFrame => reason.result(),
        _ if confirming => ("interrupted", Some("review_cancelled")),
        _ => reason.result(),
    };
    let (text_status, text_code) = code.map_or(("skipped", "stale_context"), |code| (status, code));
    let text = if command.partial { session.queue.interrupt_typing(&command.id, text_status, text_code) } else { Vec::new() };
    let rest = if confirming {
        session.queue.drain_with(Some("review_cancelled"))
    } else if needs_new_frame {
        session.queue.drain_needing_frame()
    } else {
        Vec::new()
    };
    if needs_new_frame {
        session.freshness.interrupt(now_ntp);
    }
    let ends_session = confirming || session.queue.review_interrupted();
    let text = text.iter().map(|entry| json!({"command": entry.to_json(), "status": text_status, "code": text_code}));
    let rest_code = if ends_session { "review_cancelled" } else { "stale_context" };
    let rest = rest.iter().map(|entry| dropped_entry(entry, rest_code));
    let skipped: Vec<Value> = text.chain(rest).collect();
    json!({
        "status": status,
        "code": code,
        "needsNewFrame": needs_new_frame,
        "releaseInput": needs_new_frame || loses_target,
        "endsSession": ends_session,
        "notice": if ends_session { Some("notice.confirmationInvalid") } else { reason.notice() },
        "skipped": skipped,
    })
}
