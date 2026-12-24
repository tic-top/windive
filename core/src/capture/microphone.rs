use serde::{Deserialize, Serialize};
use serde_json::{Value, json};

use super::Machine;

const ATTEMPTS: u32 = 2;
const RETRY_MS: u64 = 500;
const POLL_MS: u64 = 250;
const DEVICE_CHANGE_MS: u64 = 2000;

#[derive(Deserialize)]
#[serde(tag = "type", rename_all = "camelCase", deny_unknown_fields)]
pub(crate) enum Event {
    Enable { device: Option<String> },
    Disable {},
    DefaultChanged { device: Option<String> },
    Started { revision: u64 },
    StartFailed { revision: u64 },
    #[serde(rename_all = "camelCase")]
    Stopped { revision: u64, device: Option<String>, user_stopped: bool },
    Tick { device: Option<String> },
}

#[derive(Serialize)]
#[serde(tag = "type", rename_all = "camelCase")]
pub(crate) enum Action {
    Start { revision: u64, device: String },
    Stop {},
    Fail {},
}

#[derive(Default)]
enum Phase {
    #[default]
    Off,
    Waiting,
    Starting {
        device: String,
        attempt: u32,
    },
    Running {
        device: String,
    },
    Retrying {
        attempt: u32,
        until: u64,
    },
    Lost {
        device: String,
        deadline: u64,
        check: u64,
    },
    Failed,
}

#[derive(Default)]
pub(crate) struct Microphone {
    revision: u64,
    phase: Phase,
}

impl Microphone {
    fn open(&mut self, device: Option<String>, attempt: u32) -> Option<Action> {
        let streaming = matches!(self.phase, Phase::Starting { .. } | Phase::Running { .. } | Phase::Lost { .. });
        self.revision += 1;
        match device {
            Some(device) => {
                self.phase = Phase::Starting { device: device.clone(), attempt };
                Some(Action::Start { revision: self.revision, device })
            }
            None => {
                self.phase = Phase::Waiting;
                streaming.then_some(Action::Stop {})
            }
        }
    }

    fn fail(&mut self) -> Option<Action> {
        self.revision += 1;
        self.phase = Phase::Failed;
        Some(Action::Fail {})
    }

    fn tick(&mut self, now: u64, current: Option<String>) -> Option<Action> {
        match &mut self.phase {
            Phase::Retrying { attempt, until } if now >= *until => {
                let attempt = *attempt + 1;
                self.open(current, attempt)
            }
            Phase::Lost { device, .. } if current.as_ref() != Some(device) => self.open(current, 1),
            Phase::Lost { deadline, .. } if now >= *deadline => self.fail(),
            Phase::Lost { deadline, check, .. } => {
                *check = now.saturating_add(POLL_MS).min(*deadline);
                None
            }
            _ => None,
        }
    }
}

impl Machine for Microphone {
    type Event = Event;
    type Action = Action;

    fn step(&mut self, now: u64, event: Event) -> Option<Action> {
        match event {
            Event::Enable { device } => matches!(self.phase, Phase::Off).then(|| self.open(device, 1)).flatten(),
            Event::Disable {} => {
                let active = !matches!(self.phase, Phase::Off);
                self.revision += u64::from(active);
                self.phase = Phase::Off;
                active.then_some(Action::Stop {})
            }
            Event::DefaultChanged { device } => match &self.phase {
                Phase::Off | Phase::Failed => None,
                Phase::Running { device: current } if device.as_ref() == Some(current) => None,
                _ => self.open(device, 1),
            },
            Event::Started { revision } if revision == self.revision => {
                if let Phase::Starting { device, .. } = &self.phase {
                    self.phase = Phase::Running { device: device.clone() };
                }
                None
            }
            Event::StartFailed { revision } if revision == self.revision => match self.phase {
                Phase::Starting { attempt, .. } if attempt < ATTEMPTS => {
                    self.phase = Phase::Retrying { attempt, until: now.saturating_add(RETRY_MS) };
                    None
                }
                Phase::Starting { .. } => self.fail(),
                _ => None,
            },
            Event::Stopped { revision, device: current, user_stopped } if revision == self.revision => {
                let Phase::Running { device } = &self.phase else { return None };
                if user_stopped {
                    return self.fail();
                }
                let deadline = now.saturating_add(DEVICE_CHANGE_MS);
                self.phase = Phase::Lost { device: device.clone(), deadline, check: now };
                self.tick(now, current)
            }
            Event::Started { .. } | Event::StartFailed { .. } | Event::Stopped { .. } => None,
            Event::Tick { device } => self.tick(now, device),
        }
    }

    fn describe(&self) -> Value {
        let (phase, wake) = match self.phase {
            Phase::Off => ("off", None),
            Phase::Waiting => ("waiting", None),
            Phase::Starting { .. } => ("starting", None),
            Phase::Running { .. } => ("running", None),
            Phase::Retrying { until, .. } => ("retrying", Some(until)),
            Phase::Lost { check, .. } => ("lost", Some(check)),
            Phase::Failed => ("failed", None),
        };
        json!({"revision": self.revision, "phase": phase, "wakeAt": wake})
    }
}
