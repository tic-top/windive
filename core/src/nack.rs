//! `computer.input.nack`: tells the service which user input it has not yet
//! seen in video, so it can discount frames captured while the user was
//! acting.
//!
//! The host records each physical input as an [`Activity`] with its time;
//! before submitting a frame it asks [`Nack::before_frame`] for the NACK lines
//! to send, and after submitting it reports the frame with
//! [`Nack::did_submit`], which closes the boundaries the frame now covers.
//! Times are nanoseconds relative to the host's capture origin (the same
//! origin as the frame timestamps); the wire format is seconds with six
//! decimals.

use std::fmt::Write;

use serde_json::{Map, Value, json};

/// Input categories, in the order their lines are sent.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Activity {
    Pointer,
    Keyboard,
    /// Buttons, drags and scrolling; sent as `scope=all`.
    Click,
}

impl Activity {
    pub const ALL: [Self; 3] = [Self::Pointer, Self::Keyboard, Self::Click];

    pub fn parse(name: &str) -> Option<Self> {
        match name {
            "pointer" => Some(Self::Pointer),
            "keyboard" => Some(Self::Keyboard),
            "click" => Some(Self::Click),
            _ => None,
        }
    }

    pub fn name(self) -> &'static str {
        match self {
            Self::Pointer => "pointer",
            Self::Keyboard => "keyboard",
            Self::Click => "click",
        }
    }

    fn scope(self) -> &'static str {
        match self {
            Self::Pointer => "pointer",
            Self::Keyboard => "keyboard",
            Self::Click => "all",
        }
    }

    fn index(self) -> usize {
        self as usize
    }
}

#[derive(Clone, Copy, Debug)]
struct Boundary {
    revision: u64,
    began: Option<i64>,
    latest: i64,
    resume_after: i64,
}

/// What a frame was captured after; pass it back to [`Nack::did_submit`].
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct Observation {
    pub session: u64,
    pub revision: u64,
    pub captured_at: i64,
}

/// Lines to send before a frame. Once the event was sent, pass `advertised`
/// to [`Nack::sent`]; if sending failed, drop it and the lines repeat.
#[derive(Clone, Debug)]
pub struct Pending {
    pub event: Value,
    pub advertised: [Option<i64>; 3],
}

#[derive(Debug)]
pub struct Nack {
    session: u64,
    revision: u64,
    boundaries: [Option<Boundary>; 3],
    acknowledged: [Option<i64>; 3],
}

impl Default for Nack {
    fn default() -> Self {
        Self::new()
    }
}

/// `[-]S.ffffff`, rounded half away from zero to microseconds.
pub fn seconds(nanoseconds: i64) -> String {
    let micros = (nanoseconds.unsigned_abs() + 500) / 1000;
    let sign = if nanoseconds < 0 && micros > 0 { "-" } else { "" };
    format!("{sign}{}.{:06}", micros / 1_000_000, micros % 1_000_000)
}

impl Nack {
    pub(crate) fn active(&self) -> bool {
        self.boundaries.iter().zip(self.acknowledged).any(|(boundary, sent)| {
            boundary.is_some_and(|item| item.began.is_some() || sent.is_none_or(|time| time < item.latest))
        })
    }

    pub fn new() -> Self {
        Self { session: 1, revision: 0, boundaries: [None; 3], acknowledged: [None; 3] }
    }

    /// Forgets everything; observations taken before no longer apply.
    pub fn reset(&mut self) {
        *self = Self { session: self.session.wrapping_add(1), ..Self::new() };
    }

    /// Records user input at `time`; the boundary stays open until a frame
    /// captured after `time + quiet` is submitted.
    pub fn record(&mut self, activity: Activity, time: i64, quiet: i64) {
        if quiet < 0 {
            return;
        }
        let Some(resume_after) = time.checked_add(quiet) else { return };
        let previous = self.boundaries[activity.index()];
        self.revision = self.revision.wrapping_add(1);
        self.boundaries[activity.index()] = Some(Boundary {
            revision: self.revision,
            began: Some(previous.and_then(|b| b.began).unwrap_or(time)),
            latest: previous.map_or(time, |b| b.latest.max(time)),
            resume_after: previous.map_or(resume_after, |b| b.resume_after.max(resume_after)),
        });
    }

    /// Called before a frame captured at `captured_at` is submitted.
    /// `held_modifiers` (the modifiers the model holds down) is attached when
    /// given, even if empty.
    pub fn before_frame(&self, captured_at: i64, held_modifiers: Option<&[Value]>) -> (Observation, Option<Pending>) {
        let observation = Observation { session: self.session, revision: self.revision, captured_at };
        let mut lines = String::new();
        let mut advertised = [None; 3];
        for activity in Activity::ALL {
            let Some(boundary) = self.boundaries[activity.index()] else { continue };
            if self.acknowledged[activity.index()].is_some_and(|prior| prior >= boundary.latest) {
                continue;
            }
            if !lines.is_empty() {
                lines.push('\n');
            }
            let since = seconds(boundary.began.unwrap_or(boundary.latest));
            let _ = write!(
                lines,
                "NACK user-input scope={} since={since} latest={}",
                activity.scope(),
                seconds(boundary.latest)
            );
            advertised[activity.index()] = Some(boundary.latest);
        }
        if lines.is_empty() {
            return (observation, None);
        }
        let mut event = Map::new();
        event.insert("type".into(), "computer.input.nack".into());
        event.insert("nack".into(), lines.into());
        if let Some(held) = held_modifiers {
            event.insert("held_modifiers".into(), Value::Array(held.to_vec()));
        }
        (observation, Some(Pending { event: event.into(), advertised }))
    }

    /// The NACK event from [`Self::before_frame`] was sent.
    pub fn sent(&mut self, advertised: &[Option<i64>; 3]) {
        for (acknowledged, latest) in self.acknowledged.iter_mut().zip(advertised) {
            if let Some(latest) = *latest {
                *acknowledged = Some(acknowledged.map_or(latest, |prior| prior.max(latest)));
            }
        }
    }

    /// The frame of `observation` was submitted. Boundaries it covers close,
    /// except those in `cleaning_up` and, while buttons are down, clicks.
    pub fn did_submit(&mut self, observation: &Observation, cleaning_up: &[Activity], buttons_down: bool) {
        if observation.session != self.session {
            return;
        }
        for activity in Activity::ALL {
            let Some(boundary) = self.boundaries[activity.index()].as_mut() else { continue };
            if cleaning_up.contains(&activity)
                || (activity == Activity::Click && buttons_down)
                || observation.revision < boundary.revision
                || observation.captured_at <= boundary.resume_after
            {
                continue;
            }
            boundary.began = None;
        }
    }
}

impl Observation {
    pub fn to_json(self) -> Value {
        json!({"session": self.session, "revision": self.revision, "capturedAt": self.captured_at})
    }

    pub fn parse(value: &Value) -> Option<Self> {
        Some(Self {
            session: value.get("session")?.as_u64()?,
            revision: value.get("revision")?.as_u64()?,
            captured_at: value.get("capturedAt")?.as_i64()?,
        })
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn formats_like_cmtime_rounding() {
        assert_eq!(seconds(0), "0.000000");
        assert_eq!(seconds(-1_000), "-0.000001");
        assert_eq!(seconds(-400), "0.000000");
        assert_eq!(seconds(-500), "-0.000001");
        assert_eq!(seconds(1_000_001_500), "1.000002");
        assert_eq!(seconds(12_345_678_901), "12.345679");
    }

    #[test]
    fn quiet_period_keeps_boundary_open() {
        let mut nack = Nack::new();
        nack.record(Activity::Pointer, 20_000, 1_000_000);
        let (early, pending) = nack.before_frame(500_000, None);
        nack.sent(&pending.unwrap().advertised);
        nack.did_submit(&early, &[], false);
        nack.record(Activity::Pointer, 30_000, 0);
        let (_, pending) = nack.before_frame(2_000_000, None);
        let lines = pending.unwrap().event["nack"].as_str().unwrap().to_owned();
        assert_eq!(lines, "NACK user-input scope=pointer since=0.000020 latest=0.000030");
    }

    #[test]
    fn stale_session_is_ignored() {
        let mut nack = Nack::new();
        nack.record(Activity::Keyboard, 0, 0);
        let (old, _) = nack.before_frame(10, None);
        nack.reset();
        nack.record(Activity::Keyboard, 0, 0);
        nack.did_submit(&old, &[], false);
        let (_, pending) = nack.before_frame(10, None);
        assert!(pending.unwrap().event["nack"].as_str().unwrap().contains("since=0.000000"));
    }
}
