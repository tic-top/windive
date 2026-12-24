use SkydiveCore::network::{Counters, Network};
use serde_json::{Value, json};

#[test]
fn network_fixtures() {
    let cases: Vec<Value> = serde_json::from_str(include_str!("fixtures/network/network.json")).unwrap();
    assert!(!cases.is_empty());
    for case in cases {
        let mut network = Network::default();
        for (index, step) in case["steps"].as_array().unwrap().iter().enumerate() {
            let counters: Option<Counters> = serde_json::from_value(step["counters"].clone()).unwrap();
            let statistics = network.sample(step["nowNs"].as_u64().unwrap(), counters);
            let actual = json!({"slow": network.slow(), "statistics": statistics});
            assert_eq!(actual, step["expect"], "{} step {index}", case["name"]);
        }
    }
}
