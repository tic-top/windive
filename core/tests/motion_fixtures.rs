//! Pointer motion fixtures (tests/fixtures/motion/motion.json): rows of
//! preset, duration, easing and plan → step samples, replayed through the C
//! ABI the hosts call. `OpenSkydive --action-probe` / `--mac-probe` and
//! Tests/WindowsPointer replay the same file.
//!
//! The rows are generated from `src/motion.rs`:
//! `cargo test --test motion_fixtures -- --ignored regenerate`.

use std::ffi::CString;
use std::fs;
use std::path::{Path, PathBuf};

use SkydiveCore::ffi_motion::{
    skydive_motion_duration_ns, skydive_motion_ease, skydive_motion_plan, skydive_motion_preset, skydive_motion_step,
    skydive_motion_wake,
};
use SkydiveCore::motion::{Motion, MotionStep};
use serde_json::{Value, json};

fn path() -> PathBuf {
    Path::new(env!("CARGO_MANIFEST_DIR")).join("tests/fixtures/motion/motion.json")
}

/// Doubles are written as their IEEE-754 bits, `"0x…"`, so every JSON codec reads them exactly.
fn hex(value: f64) -> Value {
    json!(format!("0x{:016x}", value.to_bits()))
}

fn real(value: &Value) -> f64 {
    let text = value.as_str().expect("double as \"0x…\"");
    f64::from_bits(u64::from_str_radix(text.trim_start_matches("0x"), 16).unwrap())
}

/// Doubles must match bit for bit on Apple platforms, where the rows were generated with the same
/// libm the Swift client calls. Elsewhere `exp` and `log1p` come from another libm (MSVC UCRT on
/// Windows) and may differ in the last bits, so doubles may be up to `MAX_ULP` units in the last
/// place of the move's scale apart there: `max(|start.x|, |start.y|, |target.x|, |target.y|, 1)`
/// for positions, `max(|expected|, 1)` for values that belong to no move (easing). Counting ULP of the value itself would explode near 0, where a path crossing an axis
/// turns 2e-13 points into thousands of ULP. Integers (nanoseconds, deltas, flags) stay exact.
const MAX_ULP: u64 = 16;

/// The bound on this platform: exact where the fixture was generated.
fn limit() -> u64 {
    if cfg!(target_vendor = "apple") { 0 } else { MAX_ULP }
}

/// `|a − b|` in units in the last place of `scale` (0 only when the bits are equal).
fn ulps(a: f64, b: f64, scale: f64) -> u64 {
    if a.to_bits() == b.to_bits() {
        return 0;
    }
    let unit = scale.next_up() - scale;
    ((a - b).abs() / unit).ceil().max(1.0) as u64
}

/// Rows whose doubles differ from the fixture, and the largest distance seen.
#[derive(Default)]
struct Drift {
    rows: usize,
    max: u64,
}

impl Drift {
    fn close(&mut self, found: &[f64], expected: &[f64], scale: f64) -> bool {
        let distance = found.iter().zip(expected).map(|(a, b)| ulps(*a, *b, scale)).max().unwrap_or(0);
        if distance > 0 {
            self.rows += 1;
            self.max = self.max.max(distance);
        }
        distance <= limit()
    }
}

fn preset(name: Option<&str>) -> i32 {
    match name {
        None => unsafe { skydive_motion_preset(std::ptr::null()) },
        Some(name) => {
            let name = CString::new(name).unwrap();
            unsafe { skydive_motion_preset(name.as_ptr()) }
        }
    }
}

struct Plan {
    label: &'static str,
    start: (f64, f64),
    target: (f64, f64),
    points_per_unit: f64,
    preset: i32,
    speed: Option<f64>,
    holding: bool,
    local: bool,
    /// Extra nanoseconds after each wake; the last entry repeats.
    jitter: Vec<u64>,
}

impl Plan {
    fn new(label: &'static str, start: (f64, f64), target: (f64, f64), preset: i32) -> Self {
        Plan {
            label,
            start,
            target,
            points_per_unit: 1.0,
            preset,
            speed: None,
            holding: false,
            local: true,
            jitter: vec![0],
        }
    }
}

fn plan(row: &Plan, out: &mut Motion) -> i32 {
    unsafe {
        skydive_motion_plan(
            row.start.0,
            row.start.1,
            row.target.0,
            row.target.1,
            row.points_per_unit,
            row.preset,
            row.speed.is_some(),
            row.speed.unwrap_or(0.0),
            row.holding,
            row.local,
            out,
        )
    }
}

fn step_row(elapsed: u64, wake: u64, step: &MotionStep) -> Value {
    json!({"elapsedNs": elapsed, "wakeNs": wake, "x": hex(step.x), "y": hex(step.y),
           "deltaX": step.delta_x, "deltaY": step.delta_y, "done": step.done})
}

fn plans() -> Vec<Plan> {
    let mut rows = vec![
        Plan::new("balanced 600 pt right", (100.0, 100.0), (700.0, 100.0), 1),
        Plan::new("deliberate 600 pt right", (100.0, 100.0), (700.0, 100.0), 0),
        Plan::new("fast jumps", (100.0, 100.0), (1378.0, 1058.0), 2),
        Plan::new("balanced diagonal up-left", (0.0, 0.0), (-300.0, 400.0), 1),
        Plan::new("zero distance", (512.0, 384.0), (512.0, 384.0), 1),
        Plan::new("one point", (10.0, 10.0), (11.0, 10.0), 1),
        Plan::new("sub-pixel 0.375 pt", (10.0, 10.0), (10.375, 10.0), 1),
        Plan::new("fractional ends", (100.5, 200.25), (731.75, -40.5), 1),
        Plan::new("long 4000 pt", (-1000.0, 500.0), (3000.0, 500.0), 1),
        Plan::new("deliberate 2000 pt down", (800.0, -600.0), (800.0, 1400.0), 0),
        Plan { points_per_unit: 0.5, ..Plan::new("Windows 192 dpi, 1200 px = 600 pt", (0.0, 0.0), (1200.0, 0.0), 1) },
        Plan { points_per_unit: 0.8, ..Plan::new("Windows 120 dpi", (40.0, 60.0), (-460.0, 860.0), 0) },
        Plan { holding: true, ..Plan::new("drag balanced", (100.0, 100.0), (401.0, 101.0), 1) },
        Plan { speed: Some(1000.0), ..Plan::new("explicit 1000 pt/s, linear time", (0.0, 0.0), (600.0, 0.0), 1) },
        Plan { speed: Some(6000.0), ..Plan::new("explicit above 5200 moves at once", (0.0, 0.0), (600.0, 0.0), 1) },
        Plan {
            speed: Some(6000.0),
            holding: true,
            ..Plan::new("explicit above 5200 while holding animates", (0.0, 0.0), (600.0, 0.0), 1)
        },
        Plan { speed: Some(0.5), ..Plan::new("explicit below 1 pt/s is invalid", (0.0, 0.0), (1.0, 1.0), 1) },
        Plan {
            speed: Some(f64::INFINITY),
            ..Plan::new("explicit infinite speed is invalid", (0.0, 0.0), (1.0, 1.0), 1)
        },
        Plan { local: false, ..Plan::new("remote target: smoothstep", (0.0, 0.0), (6000.0, 0.0), 1) },
        Plan { local: false, ..Plan::new("remote deliberate", (300.0, 300.0), (-200.0, 900.0), 0) },
        Plan::new("unknown preset", (0.0, 0.0), (10.0, 0.0), 3),
        Plan::new("non-finite target", (0.0, 0.0), (f64::INFINITY, 0.0), 1),
        Plan { points_per_unit: 0.0, ..Plan::new("zero points per unit", (0.0, 0.0), (10.0, 0.0), 1) },
        Plan { jitter: vec![5_000_000], ..Plan::new("5 ms late wakeups", (100.0, 100.0), (700.0, 100.0), 1) },
        Plan { jitter: vec![0, 0, 40_000_000, 0], ..Plan::new("one 40 ms stall", (100.0, 100.0), (900.0, 700.0), 0) },
        Plan { jitter: vec![500_000_000], ..Plan::new("wake past the deadline", (0.0, 0.0), (600.0, 0.0), 0) },
    ];
    // Seeded random moves with sub-millisecond jitter, both presets and targets.
    let mut seed: u64 = 0x5eed_0001;
    let mut next = move || {
        seed ^= seed >> 12;
        seed ^= seed << 25;
        seed ^= seed >> 27;
        seed.wrapping_mul(0x2545_f491_4f6c_dd1d) >> 11
    };
    for index in 0..24 {
        // Quarter points keep the inputs exact in any decimal printer.
        let mut quarter = |range: u64, offset: f64| (next() % (range * 4)) as f64 / 4.0 - offset;
        let start = (quarter(3000, 1000.0), quarter(2000, 500.0));
        let target = (start.0 + quarter(4000, 2000.0), start.1 + quarter(2400, 1200.0));
        let jitter = (0..8).map(|_| if next() % 3 == 0 { next() % 3_000_000 } else { 0 }).collect();
        rows.push(Plan {
            preset: index % 2,
            holding: index % 4 == 1,
            local: index % 6 != 5,
            jitter,
            ..Plan::new("random", start, target, 0)
        });
    }
    rows
}

fn generate() -> Value {
    let presets: Vec<Value> =
        [None, Some(""), Some("deliberate"), Some("balanced"), Some("fast"), Some("Fast"), Some("slow")]
            .iter()
            .map(|name| json!({"name": name, "preset": preset(*name)}))
            .collect();

    let mut durations = Vec::new();
    let distances = [0.0, 0.25, 1.0, 50.0, 100.0, 333.5, 600.0, 1000.0, 1200.0, 2000.0, 4000.0, 12000.0, -1.0];
    for &distance in &distances {
        for &(rate, ordinary, local) in &[
            (2600.0, true, true),
            (5200.0, true, true),
            (5200.0, true, false),
            (1000.0, false, true),
            (1.0, false, true),
            (5199.75, false, false),
        ] {
            let ns = skydive_motion_duration_ns(distance, rate, ordinary, local);
            durations.push(
                json!({"distance": hex(distance), "rate": hex(rate), "ordinary": ordinary, "local": local, "ns": ns}),
            );
        }
    }

    let mut ease = Vec::new();
    let mut progress: Vec<f64> = vec![-1.0, -0.0, 0.0, 1e-300, 1.0, 1.0000000000000002, 2.0, f64::INFINITY];
    progress.extend((1..64).map(|step| step as f64 / 64.0));
    progress.extend([0.2381046532013122, 1.0 / 3.0, 0.1, 0.9, 0.9999999999999999]);
    for &value in &progress {
        ease.push(json!({"progress": hex(value), "easing": 0, "value": hex(skydive_motion_ease(value, 0))}));
        if (0.0..=1.0).contains(&value) {
            ease.push(json!({"progress": hex(value), "easing": 1, "value": hex(skydive_motion_ease(value, 1))}));
        }
    }

    let mut plans_out = Vec::new();
    for row in plans() {
        let mut motion: Motion = unsafe { std::mem::zeroed() };
        let result = plan(&row, &mut motion);
        let mut entry = json!({
            "label": row.label,
            "start": [hex(row.start.0), hex(row.start.1)], "target": [hex(row.target.0), hex(row.target.1)],
            "pointsPerUnit": hex(row.points_per_unit), "preset": row.preset,
            "speed": row.speed.map(hex), "holding": row.holding, "local": row.local, "result": result,
        });
        if result == 0 {
            entry["durationNs"] = json!(motion.duration_ns);
            entry["easing"] = json!(motion.easing);
            let mut steps = Vec::new();
            let mut elapsed = 0;
            for index in 0.. {
                let wake = unsafe { skydive_motion_wake(&motion, elapsed) };
                let late = row.jitter[index.min(row.jitter.len() - 1)];
                elapsed = if motion.duration_ns == 0 { 0 } else { wake + late };
                let mut step: MotionStep = unsafe { std::mem::zeroed() };
                unsafe { skydive_motion_step(&mut motion, elapsed, &mut step) };
                steps.push(step_row(elapsed, wake, &step));
                if step.done {
                    break;
                }
            }
            entry["steps"] = json!(steps);
        }
        plans_out.push(entry);
    }

    json!({
        "name": "motion",
        "source": "generated from src/motion.rs (cargo test --test motion_fixtures -- --ignored regenerate); replayed by tests/motion_fixtures.rs, the Swift probes and Tests/WindowsPointer",
        "presets": presets, "durations": durations, "ease": ease, "plans": plans_out,
    })
}

/// One row per line, so diffs stay readable.
fn write(fixture: &Value) -> String {
    let mut out = String::from("{\n");
    let object = fixture.as_object().unwrap();
    for (index, (key, value)) in object.iter().enumerate() {
        out += &format!(" {}: ", json!(key));
        match value {
            Value::Array(rows) => {
                out += "[\n";
                for (row_index, row) in rows.iter().enumerate() {
                    let mut row = row.clone();
                    let steps = row.as_object_mut().unwrap().remove("steps");
                    let mut text = row.to_string();
                    if let Some(Value::Array(steps)) = steps {
                        text.pop();
                        text += ",\"steps\":[\n";
                        let lines: Vec<String> = steps.iter().map(|step| format!("    {step}")).collect();
                        text += &lines.join(",\n");
                        text += "\n  ]}";
                    }
                    out += &format!("  {text}{}\n", if row_index + 1 < rows.len() { "," } else { "" });
                }
                out += " ]";
            }
            other => out += &other.to_string(),
        }
        out += if index + 1 < object.len() { ",\n" } else { "\n" };
    }
    out + "}\n"
}

#[test]
#[ignore = "rewrites the fixture"]
fn regenerate() {
    fs::create_dir_all(path().parent().unwrap()).unwrap();
    fs::write(path(), write(&generate())).unwrap();
}

/// The same replay the hosts do: read every row, call the C ABI, compare bits.
#[test]
fn motion_fixtures_through_the_abi() {
    let fixture: Value = serde_json::from_str(&fs::read_to_string(path()).unwrap()).unwrap();
    let mut calls = 0;
    let mut drift = Drift::default();
    let tiny = f64::from_bits(1);
    assert!(ulps(1.0, 1.0f64.next_up(), 1.0) == 1 && ulps(600.0, 600.0, 600.0) == 0 && ulps(tiny, 0.0, 600.0) == 1);
    for row in fixture["presets"].as_array().unwrap() {
        assert_eq!(preset(row["name"].as_str()), row["preset"].as_i64().unwrap() as i32, "{row}");
        calls += 1;
    }
    for row in fixture["durations"].as_array().unwrap() {
        let ns = skydive_motion_duration_ns(
            real(&row["distance"]),
            real(&row["rate"]),
            row["ordinary"].as_bool().unwrap(),
            row["local"].as_bool().unwrap(),
        );
        assert_eq!(ns, row["ns"].as_u64().unwrap(), "{row}");
        calls += 1;
    }
    for row in fixture["ease"].as_array().unwrap() {
        let value = skydive_motion_ease(real(&row["progress"]), row["easing"].as_i64().unwrap() as i32);
        assert!(
            drift.close(&[value], &[real(&row["value"])], real(&row["value"]).abs().max(1.0)),
            "{row}: got {value:e}"
        );
        calls += 1;
    }
    let mut steps = 0;
    for row in fixture["plans"].as_array().unwrap() {
        let mut motion: Motion = unsafe { std::mem::zeroed() };
        let speed = &row["speed"];
        let result = unsafe {
            skydive_motion_plan(
                real(&row["start"][0]),
                real(&row["start"][1]),
                real(&row["target"][0]),
                real(&row["target"][1]),
                real(&row["pointsPerUnit"]),
                row["preset"].as_i64().unwrap() as i32,
                !speed.is_null(),
                if speed.is_null() { 0.0 } else { real(speed) },
                row["holding"].as_bool().unwrap(),
                row["local"].as_bool().unwrap(),
                &mut motion,
            )
        };
        assert_eq!(result as i64, row["result"].as_i64().unwrap(), "{}", row["label"]);
        calls += 1;
        if result != 0 {
            continue;
        }
        assert_eq!(motion.duration_ns, row["durationNs"].as_u64().unwrap(), "{}", row["label"]);
        assert_eq!(motion.easing as u64, row["easing"].as_u64().unwrap(), "{}", row["label"]);
        let ends = [&row["start"][0], &row["start"][1], &row["target"][0], &row["target"][1]];
        let scale = ends.iter().map(|value| real(value).abs()).fold(1.0, f64::max);
        let mut previous = 0;
        for expected in row["steps"].as_array().unwrap() {
            let wake = unsafe { skydive_motion_wake(&motion, previous) };
            assert_eq!(wake, expected["wakeNs"].as_u64().unwrap(), "{} {expected}", row["label"]);
            previous = expected["elapsedNs"].as_u64().unwrap();
            let mut step: MotionStep = unsafe { std::mem::zeroed() };
            unsafe { skydive_motion_step(&mut motion, previous, &mut step) };
            let found = step_row(previous, wake, &step);
            let same = drift.close(&[step.x, step.y], &[real(&expected["x"]), real(&expected["y"])], scale);
            let integers =
                ["elapsedNs", "wakeNs", "deltaX", "deltaY", "done"].iter().all(|key| found[key] == expected[key]);
            assert!(same && integers, "{}: expected {expected}, got {found}", row["label"]);
            calls += 2;
            steps += 1;
        }
    }
    assert!(steps > 500, "only {steps} steps");
    eprintln!(
        "motion fixtures: {calls} calls, {steps} steps; {} rows off by up to {} ULP of the move scale (limit {})",
        drift.rows,
        drift.max,
        limit()
    );
}
