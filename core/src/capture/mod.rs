use serde::{Deserialize, Serialize, de::DeserializeOwned};
use serde_json::{Value, json};

pub mod encoder;
pub(crate) mod follow;
pub(crate) mod microphone;

const VERSION: u64 = 1;

pub(crate) trait Machine {
    type Event: DeserializeOwned;
    type Action: Serialize;

    fn step(&mut self, now: u64, event: Self::Event) -> Option<Self::Action>;
    fn describe(&self) -> Value;
}

pub(crate) fn call<M: Machine>(machine: Option<&mut M>, request: &Value) -> Value {
    let Some(machine) = machine else {
        return json!({"error": "badRequest"});
    };
    if request["version"].as_u64() != Some(VERSION) {
        return json!({"error": "unsupportedVersion"});
    }
    let Some(now) = request["now"].as_u64() else {
        return json!({"error": "badRequest"});
    };
    let Ok(event) = M::Event::deserialize(&request["event"]) else {
        return json!({"error": "badRequest"});
    };
    let action = machine.step(now, event);
    let mut reply = machine.describe();
    reply["version"] = json!(VERSION);
    reply["action"] = json!(action);
    reply
}
