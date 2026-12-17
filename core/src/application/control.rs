use super::{Application, Connection, Review, Voice};
use serde::{Deserialize, Serialize};

#[repr(C)]
#[derive(Default, Deserialize)]
#[serde(rename_all = "camelCase", default)]
pub(crate) struct Event {
    device: u64,
    quiet_ms: f64,
    kind: u32,
    code: u32,
    now_ntp: i64,
}

#[repr(C)]
#[derive(Default, Serialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct Snapshot {
    revision: u64,
    quiet_until_ns: u64,
    allowed: u32,
    pub(crate) submit: u32,
    microphone: u32,
    takeover: u32,
    record: u32,
    focused: u32,
    switching: u32,
    pointer_return_ms: u32,
    buttons_down: u64,
}

impl Snapshot {
    pub(crate) fn permits(&self, revision: u64, now: u64) -> bool {
        self.allowed != 0 && self.revision == revision && now >= self.quiet_until_ns
    }
}

#[derive(PartialEq)]
struct Held {
    device: u64,
    code: u32,
    button: bool,
}

#[derive(Default)]
pub(super) struct Control {
    held: Vec<Held>,
    overflow: [bool; 2],
    revision: u64,
    now: u64,
    quiet_until: u64,
    focused: bool,
    switching: bool,
    pub(super) cleared: bool,
}

pub(crate) fn quiet_ns(ms: f64) -> u64 {
    let nanos = (ms * 1_000_000.0).ceil();
    if (0.0..u64::MAX as f64).contains(&nanos) {
        ((ms / 1000.0 * 1_000_000.0) as u64).saturating_mul(1000)
    } else {
        0
    }
}

impl Control {
    fn buttons_down(&self) -> bool {
        self.overflow[1] || self.held.iter().any(|item| item.button)
    }

    pub(super) fn start(generation: u64) -> Self {
        Self { held: Vec::with_capacity(512), revision: generation << 32, ..Self::default() }
    }

    pub(super) fn invalidate(&mut self) {
        self.revision = self.revision.wrapping_add(1);
    }

    fn update(&mut self, event: &Event) -> bool {
        let held = Held { device: event.device, code: event.code, button: matches!(event.kind, 4 | 5) };
        match event.kind {
            2 | 4 => {
                if !self.held.contains(&held) {
                    if self.held.len() == self.held.capacity() {
                        self.overflow[held.button as usize] = true;
                    } else {
                        self.held.push(held);
                    }
                }
            }
            3 | 5 => {
                let Some(index) = self.held.iter().position(|item| *item == held) else { return false };
                self.held.swap_remove(index);
            }
            7 => {
                let before = self.held.len();
                self.held.retain(|item| item.device != event.device);
                return before != self.held.len();
            }
            8 | 9 => {
                if self.focused == (event.kind == 8) { return false }
                self.focused = event.kind == 8;
                if !self.focused { return false }
            }
            10 | 11 => {
                self.switching = event.kind == 10;
                return false;
            }
            14 | 15 => {
                let button = event.kind == 15;
                let before = self.held.len();
                self.held.retain(|item| item.button != button);
                let overflowed = std::mem::take(&mut self.overflow[button as usize]);
                return overflowed || before != self.held.len();
            }
            _ => (),
        }
        true
    }
}

impl Application {
    pub(super) fn pulse(&mut self, activity: &str) -> bool {
        let kind = match activity { "pointer" => 1, "keyboard" => 12, _ => 13 };
        let event = Event { kind, ..Event::default() };
        self.control.cleared = false;
        self.control_events(self.generation, self.control.now, &[event]).is_some_and(|state| state.takeover != 0)
    }

    pub(super) fn accepts_input(&self, now: Option<u64>) -> bool {
        let control = &self.control;
        self.connection == Connection::Ready && self.voice != Voice::Paused && !control.focused
            && !control.switching && control.overflow == [false; 2] && control.held.is_empty()
            && now.unwrap_or(control.now) >= control.quiet_until
    }

    pub(crate) fn control_events(&mut self, generation: u64, now: u64, events: &[Event]) -> Option<Snapshot> {
        if self.generation != generation || !matches!(self.connection, Connection::Connecting | Connection::Ready)
            || events.iter().any(|event| !(1..=15).contains(&event.kind)) {
            return None;
        }
        self.control.now = self.control.now.max(now);
        let mut takeover = false;
        let mut record = 0;
        for event in events {
            if !self.control.update(event) {
                continue;
            }
            let activity = match event.kind {
                7 | 8 | 14 | 15 => 0,
                1 if !self.control.buttons_down() => 1,
                2 | 3 | 12 => 2,
                _ => 3,
            };
            if activity != 0 {
                if self.voice != Voice::Paused && !self.control.focused {
                    record = activity;
                }
                if self.review == Review::Pending && activity == 1 { continue }
                self.control.quiet_until = self.control.quiet_until.max(now.saturating_add(quiet_ns(event.quiet_ms)));
            }
            self.commands.freshness.interrupt(event.now_ntp);
            self.control.invalidate();
            takeover |= !self.control.cleared || event.kind == 8;
            self.control.cleared = true;
            self.end_execution();
        }
        Some(Snapshot {
            revision: self.control.revision,
            quiet_until_ns: self.control.quiet_until,
            allowed: self.accepts_input(None).into(),
            submit: (!self.control.focused && self.voice != Voice::Paused).into(),
            microphone: (matches!(self.voice, Voice::Starting | Voice::Listening) && !self.control.focused).into(),
            takeover: takeover.into(),
            record,
            focused: self.control.focused.into(),
            switching: self.control.switching.into(),
            pointer_return_ms: 350,
            buttons_down: self.control.buttons_down().into(),
        })
    }
}
