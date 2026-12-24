use serde::{Deserialize, Serialize};
use serde_json::{Value, json};

use super::Machine;

const POLL_MS: u64 = 60;
const ATTEMPTS: u32 = 3;
const RETRY_MS: u64 = 200;

#[derive(Deserialize)]
#[serde(tag = "type", rename_all = "camelCase", deny_unknown_fields)]
pub(crate) enum Event {
    Begin { displays: Vec<i64>, shown: i64, pointer: Option<i64> },
    Pointer { display: Option<i64> },
    Select { display: i64, pointer: Option<i64> },
    Switched { generation: u64 },
    Failed { generation: u64 },
    Tick {},
    End {},
}

#[derive(Serialize)]
#[serde(tag = "type", rename_all = "camelCase")]
pub(crate) enum Action {
    Switch { generation: u64, display: i64 },
    Cancel { generation: u64 },
    Notice {},
}

#[derive(Clone, Copy, Default)]
enum Phase {
    #[default]
    Idle,
    Switching {
        attempt: u32,
    },
    Retrying {
        attempt: u32,
        until: u64,
    },
}

#[derive(Default)]
pub(crate) struct Follow {
    displays: Vec<i64>,
    shown: Option<i64>,
    target: Option<i64>,
    pointer: Option<i64>,
    peeking: bool,
    generation: u64,
    phase: Phase,
}

impl Follow {
    fn known(&self, display: Option<i64>) -> Option<i64> {
        display.filter(|display| self.displays.contains(display))
    }

    fn retarget(&mut self, display: i64) -> Option<Action> {
        if self.target == Some(display) {
            return None;
        }
        self.target = Some(display);
        self.generation += 1;
        if self.shown == Some(display) {
            self.phase = Phase::Idle;
            return Some(Action::Cancel { generation: self.generation });
        }
        self.phase = Phase::Switching { attempt: 1 };
        Some(Action::Switch { generation: self.generation, display })
    }
}

impl Machine for Follow {
    type Event = Event;
    type Action = Action;

    fn step(&mut self, now: u64, event: Event) -> Option<Action> {
        match event {
            Event::Begin { displays, shown, pointer } => {
                *self = Self { displays, generation: self.generation + 1, ..Self::default() };
                self.shown = self.known(Some(shown));
                self.target = self.shown;
                self.pointer = self.known(pointer);
                self.pointer.filter(|_| self.displays.len() > 1).and_then(|display| self.retarget(display))
            }
            Event::End {} => {
                *self = Self { generation: self.generation + 1, ..Self::default() };
                None
            }
            Event::Pointer { display } => {
                let display = self.known(display).filter(|_| self.displays.len() > 1)?;
                if self.pointer == Some(display) {
                    return None;
                }
                self.pointer = Some(display);
                self.peeking = false;
                self.retarget(display)
            }
            Event::Select { display, pointer } => {
                let display = self.known(Some(display))?;
                self.pointer = self.known(pointer).or(self.pointer);
                self.peeking = self.pointer.is_some_and(|pointer| pointer != display);
                self.retarget(display)
            }
            Event::Switched { generation } if generation == self.generation => {
                self.shown = self.target;
                self.phase = Phase::Idle;
                None
            }
            Event::Failed { generation } if generation == self.generation => match self.phase {
                Phase::Switching { attempt } if attempt < ATTEMPTS => {
                    self.phase = Phase::Retrying { attempt, until: now.saturating_add(RETRY_MS) };
                    None
                }
                Phase::Switching { .. } => {
                    self.phase = Phase::Idle;
                    self.target = self.shown;
                    Some(Action::Notice {})
                }
                _ => None,
            },
            Event::Switched { .. } | Event::Failed { .. } => None,
            Event::Tick {} => match self.phase {
                Phase::Retrying { attempt, until } if now >= until => {
                    self.phase = Phase::Switching { attempt: attempt + 1 };
                    self.target.map(|display| Action::Switch { generation: self.generation, display })
                }
                _ => None,
            },
        }
    }

    fn describe(&self) -> Value {
        let (phase, wake) = match self.phase {
            Phase::Idle => ("idle", None),
            Phase::Switching { .. } => ("switching", None),
            Phase::Retrying { until, .. } => ("retrying", Some(until)),
        };
        json!({
            "generation": self.generation, "phase": phase, "wakeAt": wake, "shown": self.shown, "target": self.target,
            "peeking": self.peeking, "pollMs": (self.displays.len() > 1).then_some(POLL_MS),
        })
    }
}
