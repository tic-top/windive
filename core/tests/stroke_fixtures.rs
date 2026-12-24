use std::path::Path;

use SkydiveCore::commands::stroke::Step;
use SkydiveCore::ffi_stroke::skydive_stroke_step;
use serde_json::{Value, json};

#[test]
fn every_press_is_released_after_its_hold() {
    let path = Path::new(env!("CARGO_MANIFEST_DIR")).join("tests/fixtures/stroke/stroke.json");
    let fixture: Value = serde_json::from_str(&std::fs::read_to_string(path).unwrap()).unwrap();
    let strokes = fixture["strokes"].as_array().unwrap();
    assert!(!strokes.is_empty());
    for stroke in strokes {
        let (kind, keys) = (stroke["kind"].as_u64().unwrap() as u32, stroke["keys"].as_u64().unwrap() as u32);
        let text_ms = stroke["textMs"].as_f64().unwrap_or(0.25);
        let mut steps = Vec::new();
        let mut step = Step::default();
        while unsafe { skydive_stroke_step(kind, keys, steps.len() as u32, text_ms, &mut step) } {
            steps.push(json!({"key": step.key, "down": step.down, "waitNs": step.wait_ns}));
        }
        assert_eq!(step, Step::default());
        assert_eq!(stroke["steps"], json!(steps), "{}", stroke["name"]);
    }
    assert!(!unsafe { skydive_stroke_step(1, 1, 0, 0.25, std::ptr::null_mut()) });
}
