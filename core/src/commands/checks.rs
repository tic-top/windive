//! Safety checks, input receipts and action freshness for one session.
//! Ported from `RealtimeSafetyChecks`, `RealtimeReceipts`
//! (Sources/OpenSkydive/RealtimeEvents.swift) and `ActionFreshness`
//! (Sources/OpenSkydive/RealtimeCommands.swift).

use std::collections::HashSet;

use serde_json::Value;

use super::Failure;
use super::command::Command;
use super::scope::{Activity, Scope};
use super::value::{Object, missing, string};
use crate::history::json::identifier;
use crate::session;

/// Why a finished safety check stops the task.
#[derive(Clone, Copy, Debug, PartialEq)]
pub enum Stop {
    /// `outcome: "blocked"`.
    Blocked,
    /// Any other outcome but `allowed` (`cancelled`, `unavailable`, missing).
    Incomplete,
}

impl Stop {
    pub fn name(self) -> &'static str {
        match self {
            Self::Blocked => "blocked",
            Self::Incomplete => "incomplete",
        }
    }
}

/// `computer.safety.started/finished` by `check_id`; commands wait while
/// any check runs.
#[derive(Default)]
pub struct Safety {
    checks: HashSet<String>,
}

impl Safety {
    pub fn checking(&self) -> bool {
        !self.checks.is_empty()
    }

    pub fn update(&mut self, event: &Object) -> Result<Option<Stop>, Failure> {
        let id = string(event.get("check_id")).filter(|id| !id.is_empty()).ok_or(Failure::InvalidSafetyId)?;
        if string(event.get("type")) == Some("computer.safety.started") {
            if self.checks.len() >= 64 || id.len() > 512 {
                return Err(Failure::TooManySafetyChecks);
            }
            self.checks.insert(id.to_owned());
            return Ok(None);
        }
        self.checks.remove(id);
        Ok(match string(event.get("outcome")) {
            Some("allowed") => None,
            Some("blocked") => Some(Stop::Blocked),
            _ => Some(Stop::Incomplete),
        })
    }
}

/// Local inputs waiting for `input.accepted`: the
/// event must come over `inference_transport`, name a tracked
/// `client_event_id` and carry a valid or null `submission_id`.
#[derive(Default)]
pub struct Receipts {
    sent: HashSet<String>,
    latest: Option<String>,
}

impl Receipts {
    pub fn track(&mut self, id: &str) -> Result<(), Failure> {
        if identifier(Some(&Value::String(id.to_owned()))).is_none() {
            return Err(Failure::InvalidInputId);
        }
        if self.sent.contains(id) {
            return Ok(());
        }
        if self.sent.len() >= 1024 {
            return Err(Failure::ReceiptBacklog);
        }
        self.sent.insert(id.to_owned());
        self.latest = Some(id.to_owned());
        Ok(())
    }

    pub fn pending(&self, id: &str) -> bool {
        self.sent.contains(id)
    }

    pub fn is_latest(&self, id: &str) -> bool {
        self.latest.as_deref() == Some(id)
    }

    pub fn refuse(&mut self, id: &str) -> bool {
        self.sent.remove(id);
        self.latest.take_if(|latest| latest == id).is_some()
    }

    pub fn is_empty(&self) -> bool {
        self.sent.is_empty()
    }

    pub fn clear(&mut self) {
        *self = Self::default();
    }

    /// Consumes a receipt. With `latest_only`, true only for the most
    /// recently tracked input; older receipts are consumed silently.
    pub fn accept(&mut self, event: &Object, latest_only: bool) -> bool {
        if event.contains_key("type") && string(event.get("type")) != Some("input.accepted") {
            return false;
        }
        if string(event.get("delivery")) != Some("inference_transport") {
            return false;
        }
        let Some(id) = identifier(event.get("client_event_id")) else { return false };
        if let Some(submission) = event.get("submission_id")
            && !missing(Some(submission))
            && identifier(Some(submission)).is_none()
        {
            return false;
        }
        if !self.sent.remove(id) {
            return false;
        }
        let current = self.latest.as_deref() == Some(id);
        if current {
            self.latest = None;
        }
        current || !latest_only
    }
}

/// Commands must refer to a frame no older than the last one acted on and
/// newer than the last user takeover (`skydive_fresh`).
#[derive(Default)]
pub struct Freshness {
    latest: i64,
    interrupted_at: i64,
    activities: [i64; 3],
    lost: i64,
}

impl Freshness {
    /// The user took over at `now_ntp` (NTP milliseconds).
    pub fn interrupt(&mut self, now_ntp: i64) {
        self.interrupted_at = self.latest.max(self.interrupted_at).max(now_ntp);
    }

    pub fn interrupt_by(&mut self, activity: Activity, now_ntp: i64) {
        let boundary = &mut self.activities[activity.index()];
        *boundary = self.latest.max(*boundary).max(now_ntp);
    }

    fn boundary(&self, scope: Scope) -> i64 {
        let lost = if scope.is_input() { self.lost } else { 0 };
        Activity::ALL
            .into_iter()
            .filter(|activity| activity.conflicts(scope))
            .map(|activity| self.activities[activity.index()])
            .fold(self.interrupted_at.max(lost), i64::max)
    }

    pub fn lose(&mut self, command: &Command, now_ntp: i64) {
        let scope = Scope::of(&command.kind);
        if scope.is_input() {
            self.lost = self.boundary(scope).max(command.capture_ntp.unwrap_or(0).min(now_ntp));
        }
    }

    pub fn interrupted(&self, command: &Command) -> bool {
        let boundary = self.boundary(Scope::of(&command.kind));
        boundary > 0 && command.capture_ntp.unwrap_or(0) <= boundary
    }

    pub fn accepts(&mut self, command: &Command, now_ntp: i64) -> bool {
        if matches!(command.kind.as_str(), "computer.release" | "computer.stop" | "computer.hangup" | "computer.task.finish") {
            return true;
        }
        if command.invalid_capture {
            return false;
        }
        if !self.current(command, now_ntp) {
            return false;
        }
        self.latest = command.capture_ntp.unwrap_or(0);
        true
    }

    pub fn current(&self, command: &Command, now_ntp: i64) -> bool {
        let stamp = command.capture_ntp.unwrap_or(0);
        session::fresh(self.latest, self.boundary(Scope::of(&command.kind)), stamp, now_ntp)
    }
}
