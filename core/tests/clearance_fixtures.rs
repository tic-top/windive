use std::collections::{BTreeMap, BTreeSet};
use std::path::Path;

use SkydiveCore::ffi_control::{skydive_control_clearance, skydive_control_clearance_ended};
use serde_json::Value;

#[test]
fn clearance_rules_cover_every_state() {
    let path = Path::new(env!("CARGO_MANIFEST_DIR")).join("tests/fixtures/clearance/clearance.json");
    let fixture: Value = serde_json::from_str(&std::fs::read_to_string(path).unwrap()).unwrap();
    let names: Vec<&str> = fixture["state"].as_array().unwrap().iter().map(|name| name.as_str().unwrap()).collect();
    let actions = fixture["actions"].as_object().unwrap();
    let mut reached = BTreeSet::new();
    for (name, code) in fixture["contacts"].as_object().unwrap() {
        for bits in 0..1u32 << names.len() {
            let state: BTreeMap<&str, bool> =
                names.iter().enumerate().map(|(index, name)| (*name, bits >> index & 1 == 1)).collect();
            let rules: Vec<&Value> = fixture["rules"]
                .as_array()
                .unwrap()
                .iter()
                .filter(|rule| {
                    rule["contact"] == name.as_str()
                        && rule["when"].as_object().unwrap().iter().all(|(key, value)| *value == state[key.as_str()])
                })
                .collect();
            assert_eq!(rules.len(), 1, "{name} {state:?}");
            let action = skydive_control_clearance(
                code.as_u64().unwrap() as u32,
                state["visible"],
                state["focused"],
                state["over"],
            );
            assert_eq!(actions[rules[0]["action"].as_str().unwrap()], action, "{name} {state:?}");
            reached.insert(u64::from(action));
        }
    }
    assert_eq!(reached, actions.values().map(|value| value.as_u64().unwrap()).collect());
    for step in fixture["ended"].as_array().unwrap() {
        let ended = skydive_control_clearance_ended(step["held"].as_bool().unwrap(), step["idleMs"].as_f64().unwrap());
        assert_eq!(step["ended"], ended, "{step}");
    }
}
