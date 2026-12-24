//! `computer.confirm`: the request a host shows for approval and the rules
//! for deciding it. The original reads `at`, `ms: Double` and `action`, keeps
//! each coordinate in [0, 32768] and requires 0 < ms ≤ 10000. Ported from
//! `RealtimeConfirmation.Request` and `Review`
//! (Sources/OpenSkydive/RealtimeConfirmation.swift).

use std::sync::LazyLock;

use regex::Regex;
use serde_json::{Value, json};

use super::Session;
use super::command::Command;
use super::value::{number, string};

static ACTION: LazyLock<Regex> = LazyLock::new(|| Regex::new(r"\A\p{L}[\p{L}\p{M} '’-]{0,31}\z").unwrap());

/// A valid confirmation: the frame pixel to approve and how long to wait.
#[derive(Clone, Debug, PartialEq)]
pub struct Request {
    pub id: String,
    pub action: String,
    pub at: (i64, i64),
    pub ms: f64,
}

impl Request {
    pub fn to_json(&self) -> Value {
        json!({"id": self.id, "action": self.action, "at": [self.at.0, self.at.1], "ms": self.ms})
    }
}

/// The request in `command`, for a frame of `width`×`height` pixels, or
/// `None` when it is invalid or input is held.
pub fn request(command: &Command, width: i64, height: i64, holding: bool) -> Option<Request> {
    let fields = &command.fields;
    if holding || !command.is("computer.confirm") || command.invalid_capture || fields.len() != 4 {
        return None;
    }
    let pair = fields.get("at")?.as_array().filter(|pair| pair.len() == 2)?;
    let x = number(pair.first()).filter(|x| (0.0..=32768.0).contains(x) && *x < width as f64)?;
    let y = number(pair.get(1)).filter(|y| (0.0..=32768.0).contains(y) && *y < height as f64)?;
    let ms = number(fields.get("ms")).filter(|ms| *ms > 0.0 && *ms <= 10_000.0)?;
    let action = string(fields.get("action")).filter(|a| a.len() <= 128 && ACTION.is_match(a))?;
    Some(Request { id: command.id.clone(), action: action.to_owned(), at: (x as i64, y as i64), ms })
}

/// `computer.confirm.cancel` with no other field and a usable capture stamp.
pub fn cancel_is_valid(command: &Command) -> bool {
    command.is("computer.confirm.cancel") && command.fields.len() == 1 && !command.invalid_capture
}

pub fn permits(command: &Command, target: (i64, i64), at_target: bool) -> bool {
    if command.invalid_capture || target.0 < 0 || target.1 < 0 {
        return false;
    }
    match command.kind.as_str() {
        "computer.move" => command.coordinate("x", -1) == Ok(target.0) && command.coordinate("y", -1) == Ok(target.1),
        "computer.click" | "computer.drag" => at_target,
        "computer.sleep" | "computer.wait" => true,
        _ => false,
    }
}

#[derive(Clone, Copy, Debug, PartialEq)]
pub enum Outcome {
    Approved,
    Denied,
    TimedOut,
    Cancelled,
    Invalid,
}

impl Outcome {
    pub fn name(self) -> &'static str {
        match self {
            Self::Approved => "approved",
            Self::Denied => "denied",
            Self::TimedOut => "timedOut",
            Self::Cancelled => "cancelled",
            Self::Invalid => "invalid",
        }
    }

    pub fn parse(name: &str) -> Option<Self> {
        [Self::Approved, Self::Denied, Self::TimedOut, Self::Cancelled, Self::Invalid].into_iter().find(|o| o.name() == name)
    }

    /// The command result: approved succeeds, anything else is interrupted
    /// with `review_cancelled`.
    pub fn result(self) -> Value {
        match self {
            Self::Approved => json!({"status": "succeeded", "code": null}),
            _ => json!({"status": "interrupted", "code": "review_cancelled"}),
        }
    }
}

/// The user's `decision` at `now` (monotonic seconds) on a review whose
/// current outcome is `outcome`. Only the first decision counts, except that
/// an approval can still be withdrawn; anything at or after `deadline` times out.
pub fn decide(outcome: Option<Outcome>, decision: Outcome, deadline: f64, now: f64) -> Option<Outcome> {
    if outcome.is_none() || (outcome == Some(Outcome::Approved) && decision != Outcome::Approved) {
        Some(if now < deadline { decision } else { Outcome::TimedOut })
    } else {
        outcome
    }
}

/// The settled outcome while waiting: the review is cancelled once it is no
/// longer `current` and times out at `deadline`.
pub fn check(outcome: Option<Outcome>, deadline: f64, now: f64, current: bool) -> Option<Outcome> {
    if !current {
        Some(Outcome::Cancelled)
    } else if now >= deadline {
        Some(Outcome::TimedOut)
    } else {
        outcome
    }
}

pub fn approved(session: &mut Session, now_ntp: i64) -> Value {
    let dropped = session.queue.drain_needing_frame();
    session.freshness.interrupt(now_ntp);
    let ends_session = !dropped.is_empty() || session.queue.review_interrupted();
    let skipped: Vec<Value> = dropped.iter().map(|entry| super::fault::dropped_entry(entry, "review_cancelled")).collect();
    json!({"endsSession": ends_session, "skipped": skipped})
}
