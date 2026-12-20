use std::num::NonZeroU64;

use serde::{Deserialize, Serialize};
use serde_json::{Value, json};

use crate::history::Scope;

const VERSION: u32 = 1;

#[derive(Deserialize)]
#[serde(deny_unknown_fields)]
struct Request<'a> {
    version: u32,
    generation: u64,
    now: u64,
    #[serde(borrow)]
    event: Event<'a>,
}

#[derive(Deserialize)]
#[serde(tag = "type", rename_all = "camelCase", deny_unknown_fields)]
enum Event<'a> {
    SetScope { account: Option<&'a str>, target: &'a str },
    Reserve { deadline: u64 },
    Ready { handle: NonZeroU64 },
    Consume {},
    Refused { stage: RefusalStage },
    Connected { path: Path },
    Cancel {},
    Tick {},
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
enum RefusalStage {
    Preparation,
    ReservedConnection,
}

#[derive(Clone, Copy, PartialEq, Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
enum Path {
    Reserved,
    Ordinary,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
enum Reason {
    ScopeChanged,
    Expired,
    Cancelled,
    Refused,
}

#[derive(Serialize)]
#[serde(tag = "type", rename_all = "camelCase")]
enum Action {
    Prepare { generation: u64 },
    Invalidate { generation: u64, reason: Reason },
    ConnectReserved { generation: u64, handle: NonZeroU64 },
    ConnectOrdinary { generation: u64 },
    ConnectionReady { generation: u64, path: Path },
}

#[derive(Default)]
enum State {
    #[default]
    Empty,
    Reserving {
        deadline: u64,
    },
    Ready {
        deadline: u64,
        handle: NonZeroU64,
    },
    Connecting(Path),
    Finished(Path),
}

impl State {
    fn phase(&self) -> &'static str {
        match self {
            Self::Empty => "empty",
            Self::Reserving { .. } => "reserving",
            Self::Ready { .. } => "ready",
            Self::Connecting(Path::Reserved) | Self::Finished(Path::Reserved) => "consumed",
            Self::Connecting(Path::Ordinary) | Self::Finished(Path::Ordinary) => "fallback",
        }
    }

    fn active(&self) -> bool {
        matches!(self, Self::Reserving { .. } | Self::Ready { .. } | Self::Connecting(_))
    }

    fn expired(&self, now: u64) -> bool {
        matches!(self, Self::Reserving { deadline } | Self::Ready { deadline, .. } if now >= *deadline)
    }
}

#[derive(Default)]
pub(crate) struct Reservation {
    scope: Option<Scope>,
    generation: u64,
    now: u64,
    state: State,
}

impl Reservation {
    fn invalidate(&mut self, next: u64, reason: Reason) -> Option<Action> {
        let generation = self.generation;
        self.generation = next;
        std::mem::take(&mut self.state).active().then_some(Action::Invalidate { generation, reason })
    }

    fn step(&mut self, request: Request<'_>) -> Result<Option<Action>, &'static str> {
        let generation = self.generation;
        if request.generation != generation {
            return Err("staleGeneration");
        }
        let next = generation.checked_add(1).ok_or("generationExhausted")?;
        self.now = self.now.max(request.now);
        if let Event::SetScope { account, target } = request.event {
            let scope = Scope::new(account, target);
            if self.scope != scope {
                self.scope = scope;
                return Ok(self.invalidate(next, Reason::ScopeChanged));
            }
        }
        if self.state.expired(self.now) {
            return Ok(self.invalidate(next, Reason::Expired));
        }

        Ok(match (&self.state, request.event) {
            (State::Empty | State::Finished(_), Event::Reserve { deadline })
                if self.scope.is_some() && self.now < deadline =>
            {
                self.generation = next;
                self.state = State::Reserving { deadline };
                Some(Action::Prepare { generation: next })
            }
            (State::Reserving { deadline }, Event::Ready { handle }) => {
                self.state = State::Ready { deadline: *deadline, handle };
                None
            }
            (_, Event::Ready { .. }) => return Err("unexpectedReady"),
            (State::Ready { handle, .. }, Event::Consume {}) => {
                let handle = *handle;
                self.state = State::Connecting(Path::Reserved);
                Some(Action::ConnectReserved { generation, handle })
            }
            (State::Reserving { .. }, Event::Refused { stage: RefusalStage::Preparation }) => {
                self.invalidate(next, Reason::Refused)
            }
            (State::Connecting(Path::Reserved), Event::Refused { stage: RefusalStage::ReservedConnection }) => {
                self.state = State::Connecting(Path::Ordinary);
                Some(Action::ConnectOrdinary { generation })
            }
            (State::Connecting(expected), Event::Connected { path }) if *expected == path => {
                self.state = State::Finished(path);
                Some(Action::ConnectionReady { generation, path })
            }
            (state, Event::Cancel {}) if state.active() => self.invalidate(next, Reason::Cancelled),
            _ => None,
        })
    }
}

pub(crate) fn call(reservation: Option<&mut Reservation>, request: &Value) -> Value {
    let Some(reservation) = reservation else {
        return json!({"error": "badRequest"});
    };
    let Ok(request) = Request::deserialize(request) else {
        return json!({"error": "badRequest"});
    };
    if request.version != VERSION {
        return json!({"error": "unsupportedVersion"});
    }
    let (action, error) = match reservation.step(request) {
        Ok(action) => (action, None),
        Err(error) => (None, Some(error)),
    };
    let mut reply = json!({
        "version": VERSION,
        "generation": reservation.generation,
        "phase": reservation.state.phase(),
        "action": action,
    });
    if let Some(error) = error {
        reply["error"] = json!(error);
    }
    reply
}
