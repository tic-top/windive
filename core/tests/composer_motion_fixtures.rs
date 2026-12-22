use std::fs;
use std::path::{Path, PathBuf};

use SkydiveCore::composer_motion::{Fold, Highlight};
use SkydiveCore::ffi_composer_motion::{
    skydive_composer_fold, skydive_composer_fold_drop, skydive_composer_fold_spring, skydive_composer_fold_width,
    skydive_composer_highlight_opacity, skydive_composer_highlight_target, skydive_composer_orb_turn,
    skydive_composer_shimmer, skydive_composer_submit, skydive_composer_submit_duration,
};
use serde_json::{Value, json};

const MAX_ULP: f64 = 16.0;
const MIN_SCALE: f64 = 8.0;

fn path() -> PathBuf {
    Path::new(env!("CARGO_MANIFEST_DIR")).join("tests/fixtures/composer_motion/composer_motion.json")
}

fn hex(value: f64) -> Value {
    json!(format!("0x{:016x}", value.to_bits()))
}

fn real(value: &Value) -> f64 {
    let text = value.as_str().expect("double as \"0x…\"");
    f64::from_bits(u64::from_str_radix(text.trim_start_matches("0x"), 16).unwrap())
}

fn close(found: f64, expected: f64) -> bool {
    if cfg!(target_vendor = "apple") {
        return found.to_bits() == expected.to_bits();
    }
    let scale = expected.abs().max(MIN_SCALE);
    (found - expected).abs() <= MAX_ULP * (scale.next_up() - scale)
}

fn same(found: &Value, expected: &Value) -> bool {
    match (found, expected) {
        (Value::Object(found), Value::Object(expected)) => {
            found.len() == expected.len()
                && found.iter().all(|(key, value)| expected.get(key).is_some_and(|other| same(value, other)))
        }
        (Value::String(_), Value::String(_)) => close(real(found), real(expected)),
        _ => found == expected,
    }
}

fn submit_row(elapsed: f64) -> Value {
    let motion = skydive_composer_submit(elapsed);
    json!({"elapsed": hex(elapsed), "pressScale": hex(motion.press_scale), "pillScale": hex(motion.pill_scale),
           "pillShift": hex(motion.pill_shift), "settled": motion.settled})
}

fn spring_row(to: f64) -> Value {
    let spring = skydive_composer_fold_spring(to);
    json!({"to": hex(to), "response": hex(spring.response), "dampingFraction": hex(spring.damping_fraction),
           "blendDuration": hex(spring.blend_duration)})
}

fn fold_row(from: f64, to: f64, velocity: f64, elapsed: f64) -> Value {
    let sample = skydive_composer_fold(Fold { from, to, velocity }, elapsed);
    json!({"from": hex(from), "to": hex(to), "velocity": hex(velocity), "elapsed": hex(elapsed),
           "progress": hex(sample.progress), "speed": hex(sample.velocity), "settled": sample.settled})
}

fn width_row(progress: f64, field: f64, diameter: f64) -> Value {
    json!({"progress": hex(progress), "fieldWidth": hex(field), "diameter": hex(diameter),
           "width": hex(skydive_composer_fold_width(progress, field, diameter))})
}

fn drop_row(progress: f64, diameter: f64, orb: f64) -> Value {
    json!({"progress": hex(progress), "diameter": hex(diameter), "orb": hex(orb),
           "drop": hex(skydive_composer_fold_drop(progress, diameter, orb))})
}

fn target_row(flags: [bool; 4]) -> Value {
    let [enabled, hovered, pressed, reduce_motion] = flags;
    let target = skydive_composer_highlight_target(enabled, hovered, pressed, reduce_motion);
    json!({"enabled": enabled, "hovered": hovered, "pressed": pressed, "reduceMotion": reduce_motion,
           "to": hex(target.to), "duration": hex(target.duration)})
}

fn opacity_row(from: f64, to: f64, duration: f64, elapsed: f64) -> Value {
    json!({"from": hex(from), "to": hex(to), "duration": hex(duration), "elapsed": hex(elapsed),
           "opacity": hex(skydive_composer_highlight_opacity(Highlight { from, to, duration }, elapsed))})
}

fn turn_row(from: f64, turning: bool, elapsed: f64) -> Value {
    let turn = skydive_composer_orb_turn(from, turning, elapsed);
    json!({"from": hex(from), "turning": turning, "elapsed": hex(elapsed), "angle": hex(turn.angle),
           "settled": turn.settled})
}

fn shimmer_row(time: f64) -> Value {
    let shimmer = skydive_composer_shimmer(time);
    json!({"time": hex(time), "start": hex(shimmer.start), "end": hex(shimmer.end), "opacity": hex(shimmer.opacity)})
}

fn steps(count: u32, unit: f64) -> impl Iterator<Item = f64> {
    (0..=count).map(move |index| f64::from(index) * unit)
}

fn generate() -> Value {
    let submit: Vec<_> = [-0.5].into_iter().chain(steps(48, 1.0 / 64.0)).map(submit_row).collect();
    let folds: Vec<_> = [(0.0, 1.0, 0.0), (1.0, 0.0, 0.0), (0.4, 1.0, -5.5), (0.7, 0.0, 6.25), (1.0, 1.0, 0.0)]
        .into_iter()
        .flat_map(|(from, to, velocity)| {
            steps(40, 1.0 / 32.0).map(move |elapsed| fold_row(from, to, velocity, elapsed))
        })
        .collect();
    let widths: Vec<_> = steps(24, 0.125)
        .flat_map(|step| [(240.0, 36.0), (172.0, 27.0)].map(|(field, diameter)| width_row(step - 1.0, field, diameter)))
        .collect();
    let drops: Vec<_> = steps(12, 0.125).map(|step| drop_row(step - 0.25, 36.0, 54.0)).collect();
    let targets: Vec<_> = (0..16).map(|bits| target_row([1, 2, 4, 8].map(|flag| bits & flag != 0))).collect();
    let opacities: Vec<_> = [(0.0, 0.12, 0.2), (0.36, 0.0, 0.2), (0.36, 0.12, 0.2), (0.0, 0.36, 0.0)]
        .into_iter()
        .flat_map(|(from, to, duration)| {
            steps(16, 1.0 / 64.0).map(move |elapsed| opacity_row(from, to, duration, elapsed))
        })
        .collect();
    let turns: Vec<_> = [(0.0, true), (2.0, true), (0.0, false), (0.5, false), (0.55, false), (1.1, false), (6.0, false)]
        .into_iter()
        .flat_map(|(from, turning)| steps(12, 0.125).map(move |elapsed| turn_row(from, turning, elapsed)))
        .collect();
    let shimmers: Vec<_> = steps(32, 0.125).chain([54_321.0, 787_654_321.5]).map(shimmer_row).collect();
    json!({
        "submitDuration": hex(skydive_composer_submit_duration()),
        "submit": submit,
        "springs": [spring_row(0.0), spring_row(1.0)],
        "folds": folds,
        "widths": widths,
        "drops": drops,
        "highlightTargets": targets,
        "highlightOpacities": opacities,
        "orbTurns": turns,
        "shimmers": shimmers,
    })
}

fn replay(row: &Value, section: &str) -> Value {
    let double = |key: &str| real(&row[key]);
    let flag = |key: &str| row[key].as_bool().unwrap();
    match section {
        "submit" => submit_row(double("elapsed")),
        "springs" => spring_row(double("to")),
        "folds" => fold_row(double("from"), double("to"), double("velocity"), double("elapsed")),
        "widths" => width_row(double("progress"), double("fieldWidth"), double("diameter")),
        "drops" => drop_row(double("progress"), double("diameter"), double("orb")),
        "highlightTargets" => target_row(["enabled", "hovered", "pressed", "reduceMotion"].map(flag)),
        "highlightOpacities" => opacity_row(double("from"), double("to"), double("duration"), double("elapsed")),
        "orbTurns" => turn_row(double("from"), flag("turning"), double("elapsed")),
        "shimmers" => shimmer_row(double("time")),
        _ => panic!("unknown section {section}"),
    }
}

#[test]
fn replays_through_the_c_abi() {
    let fixture: Value = serde_json::from_str(&fs::read_to_string(path()).unwrap()).unwrap();
    let mut rows = 0;
    for (section, value) in fixture.as_object().unwrap() {
        if section == "submitDuration" {
            assert!(close(skydive_composer_submit_duration(), real(value)));
            continue;
        }
        for row in value.as_array().unwrap() {
            let found = replay(row, section);
            assert!(same(&found, row), "{section}: {found} is not {row}");
            rows += 1;
        }
    }
    assert!(rows > 480, "{rows}");
}

#[test]
#[ignore]
fn regenerate() {
    fs::write(path(), serde_json::to_string_pretty(&generate()).unwrap() + "\n").unwrap();
}
