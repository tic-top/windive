use super::{Application, Connection, Review, Voice};
use crate::commands::scope::{Activity, Scope};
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

const EVERYTHING: u32 = 4;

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
    quiet_until: [u64; 3],
    focused: bool,
    menu: bool,
    switching: bool,
    pub(super) reported: u32,
}

pub(crate) fn quiet_ns(ms: f64) -> u64 {
    if valid_quiet(ms) { ((ms / 1000.0 * 1_000_000.0) as u64).saturating_mul(1000) } else { 0 }
}

pub(crate) fn valid_quiet(ms: f64) -> bool {
    (0.0..u64::MAX as f64).contains(&(ms * 1_000_000.0).ceil())
}

impl Control {
    fn buttons_down(&self) -> bool {
        self.overflow[1] || self.held.iter().any(|item| item.button)
    }

    fn keys_down(&self) -> bool {
        self.overflow[0] || self.held.iter().any(|item| !item.button)
    }

    fn quiet_until(&self, scope: Scope) -> u64 {
        let conflicting = Activity::ALL.into_iter().filter(|activity| activity.conflicts(scope));
        conflicting.map(|activity| self.quiet_until[activity.index()]).max().unwrap_or(0)
    }

    fn permits(&self, scope: Scope, now: u64) -> bool {
        !(self.keys_down() && Activity::Keyboard.conflicts(scope)
            || self.buttons_down() && Activity::Click.conflicts(scope)
            || now < self.quiet_until(scope))
    }

    fn user_busy(&self) -> bool {
        self.focused || self.menu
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
            8 | 9 | 16 | 17 => {
                let waiting = if event.kind < 10 { &mut self.focused } else { &mut self.menu };
                let begins = matches!(event.kind, 8 | 16);
                if std::mem::replace(waiting, begins) == begins || !begins { return false }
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
        self.control.reported = 0;
        self.control_events(self.generation, self.control.now, &[event]).is_some_and(|state| state.takeover == EVERYTHING)
    }

    pub(super) fn permits(&self, scope: Scope, now: Option<u64>) -> bool {
        let control = &self.control;
        self.connection == Connection::Ready && !control.user_busy()
            && !control.switching && control.permits(scope, now.unwrap_or(control.now))
    }

    pub(crate) fn control_events(&mut self, generation: u64, now: u64, events: &[Event]) -> Option<Snapshot> {
        if self.generation != generation || !matches!(self.connection, Connection::Connecting | Connection::Ready)
            || events.iter().any(|event| !(1..=17).contains(&event.kind)) {
            return None;
        }
        self.control.now = self.control.now.max(now);
        let mut takeover = 0;
        let mut record = 0;
        for event in events {
            if !self.control.update(event) {
                continue;
            }
            let activity = match event.kind {
                8 | 16 => None,
                1 if !self.control.buttons_down() => Some(Activity::Pointer),
                2 | 3 | 12 | 14 => Some(Activity::Keyboard),
                _ => Some(Activity::Click),
            };
            if let Some(activity) = activity.filter(|_| !matches!(event.kind, 7 | 14 | 15)) {
                if !self.control.user_busy() {
                    record = activity as u32;
                }
                if self.review == Review::Pending && activity == Activity::Pointer { continue }
                let quiet_until = &mut self.control.quiet_until[activity.index()];
                *quiet_until = (*quiet_until).max(now.saturating_add(quiet_ns(event.quiet_ms)));
            }
            let contained = activity.filter(|activity| {
                self.review == Review::None && !self.running.is_some_and(|scope| activity.conflicts(scope))
            });
            match contained {
                Some(activity) => {
                    self.commands.freshness.interrupt_by(activity, event.now_ntp);
                    if self.running.is_none() { self.control.invalidate() }
                }
                None => {
                    self.commands.freshness.interrupt(event.now_ntp);
                    self.control.invalidate();
                    self.end_execution();
                }
            }
            let level = contained.map_or(EVERYTHING, |activity| activity as u32);
            if level > self.control.reported || matches!(event.kind, 8 | 16) {
                takeover = takeover.max(level);
            }
            self.control.reported = self.control.reported.max(level);
        }
        let scope = self.running.unwrap_or(Scope::Everything);
        Some(Snapshot {
            revision: self.control.revision,
            quiet_until_ns: self.control.quiet_until(scope),
            allowed: self.permits(scope, None).into(),
            submit: (!self.control.user_busy()).into(),
            microphone: (matches!(self.voice, Voice::Starting | Voice::Listening)
                && !self.control.focused
                && (self.connection == Connection::Ready || !self.reconnect.replaying))
                .into(),
            takeover,
            record,
            focused: self.control.focused.into(),
            switching: self.control.switching.into(),
            pointer_return_ms: 350,
            buttons_down: self.control.buttons_down().into(),
        })
    }
}
