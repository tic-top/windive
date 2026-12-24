use std::fs;
use std::path::Path;

use SkydiveCore::cursor::treatment::Mark;
use SkydiveCore::ffi_treatment::{
    skydive_cursor_effects_create, skydive_cursor_effects_destroy, skydive_cursor_effects_event, skydive_cursor_effects_marks,
};
use serde_json::Value;

fn number(value: &Value) -> f64 {
    value.as_f64().unwrap()
}

#[test]
fn click_effects_follow_the_official_constants() {
    let path = Path::new(env!("CARGO_MANIFEST_DIR")).join("tests/fixtures/cursor/effects.json");
    let recording: Value = serde_json::from_str(&fs::read_to_string(path).unwrap()).unwrap();
    let mut frames = 0;
    for run in recording["runs"].as_array().unwrap() {
        let effects = skydive_cursor_effects_create(number(&run["start"][0]), number(&run["start"][1]));
        for step in run["steps"].as_array().unwrap() {
            let label = format!("{} at {}", run["name"], step["now"]);
            let now = number(&step["now"]);
            if let Some(to) = step["to"].as_array() {
                let (pressed, reduced) = (step["pressed"] == true, step["reduced"] == true);
                let active =
                    unsafe { skydive_cursor_effects_event(effects, pressed, number(&to[0]), number(&to[1]), now, reduced) };
                assert_eq!(active, step["active"] == true, "{label}");
            }
            let mut marks = [Mark::default(); 8];
            let count = unsafe { skydive_cursor_effects_marks(effects, now, number(&run["scale"]), marks.as_mut_ptr(), 8) };
            let expected = step["marks"].as_array().unwrap();
            assert_eq!(count as usize, expected.len(), "{label}");
            for (mark, expected) in marks.iter().zip(expected) {
                let found = [
                    mark.from_x, mark.from_y, mark.to_x, mark.to_y, mark.width, mark.radius, mark.opacity, mark.tint,
                ];
                for (value, expected) in found.into_iter().zip(expected.as_array().unwrap()) {
                    assert!((value - number(expected)).abs() <= 1e-9, "{label}: {value} differs from {expected}");
                }
            }
            frames += 1;
        }
        unsafe { skydive_cursor_effects_destroy(effects) };
    }
    assert_eq!(frames, 10);
}
