use std::fs;
use std::path::{Path, PathBuf};

use SkydiveCore::ffi_glass::*;
use SkydiveCore::ffi_visual::Point;
use SkydiveCore::glass::material::{Input, Life, Look};
use SkydiveCore::glass::platter::{Content, Frame, Size};
use SkydiveCore::visual::blossom::Wall;
use serde_json::{Value, json};

const MAX_ULP: f64 = 64.0;
const MIN_SCALE: f64 = 64.0;
const POINTS: usize = 512;

fn path() -> PathBuf {
    Path::new(env!("CARGO_MANIFEST_DIR")).join("tests/fixtures/glass/glass.json")
}

fn hex(value: f64) -> String {
    format!("0x{:016x}", value.to_bits())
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

fn flag(value: bool) -> f64 {
    f64::from(u8::from(value))
}

fn frame(values: &[f64]) -> Frame {
    let content = |at: usize| Content { opacity: values[at], scale: values[at + 1], blur: values[at + 2] };
    Frame { width: values[0], height: values[1], radius: values[2], outgoing: content(3), incoming: content(6) }
}

fn numbers(frame: Frame) -> Vec<f64> {
    let Frame { width, height, radius, outgoing, incoming } = frame;
    vec![width, height, radius, outgoing.opacity, outgoing.scale, outgoing.blur, incoming.opacity, incoming.scale, incoming.blur]
}

fn size(values: &[f64]) -> Size {
    Size { width: values[0], height: values[1], radius: values[2] }
}

fn look(life: &mut Life, values: &[f64]) -> Vec<f64> {
    let input = Input {
        now: values[0],
        level: values[1],
        petals: values[2],
        working: values[3] != 0.0,
        reduce_motion: values[4] != 0.0,
    };
    let mut look = std::mem::MaybeUninit::<Look>::uninit();
    unsafe { skydive_glass_blossom_tick(life, input, skydive_glass_blossom_timing(), look.as_mut_ptr()) };
    let look = unsafe { look.assume_init() };
    let material = [look.material.face, look.material.rim, look.material.glint, look.material.rates];
    material
        .iter()
        .chain([&look.pulse, &look.swirl])
        .flatten()
        .map(|value| f64::from(*value))
        .chain([f64::from(look.scale), look.level, look.frame])
        .chain(look.glows.iter().flat_map(|glow| [glow.x, glow.y, glow.radius, glow.opacity]))
        .collect()
}

fn call(name: &str, values: &[f64], life: &mut Life) -> Vec<f64> {
    let v = |index: usize| values[index];
    match name {
        "halo" => {
            let halo = skydive_glass_halo(v(0));
            vec![halo.width, halo.opacity, flag(halo.settled)]
        }
        "header" => {
            let header = skydive_glass_header(v(0), v(1), v(2), v(3), v(4) != 0.0);
            vec![
                header.width,
                header.height,
                header.radius,
                header.petals,
                header.face_opacity,
                header.face_blur,
                header.content_opacity,
                header.content_blur,
            ]
        }
        "contour" => {
            let mut points = [Point { x: 0.0, y: 0.0 }; POINTS];
            let wall = Wall::default();
            let count =
                unsafe { skydive_glass_contour(&wall, v(0), v(1), v(2), v(3), v(4), points.as_mut_ptr(), POINTS as u32) };
            let shown = points[..count as usize].iter().step_by(7).flat_map(|point| [point.x, point.y]);
            [f64::from(count)].into_iter().chain(shown).collect()
        }
        "departing" => numbers(skydive_glass_departing(skydive_glass_resting(size(values)))),
        "replacement" => numbers(skydive_glass_replacement(frame(values), size(&values[9..]), v(12))),
        "progress" => {
            let timing = skydive_glass_replacement_timing(frame(values), size(&values[9..]));
            vec![timing.duration, timing.response, timing.bounce, skydive_glass_replacement_progress(timing, v(12))]
        }
        "materialized" => vec![skydive_glass_materialized(v(0), v(1))],
        "landed" => vec![skydive_glass_landed(v(0))],
        "landing" => {
            let landing = skydive_glass_landing(v(0), v(1));
            vec![landing.width, landing.petals, landing.title]
        }
        "widened" => vec![skydive_glass_widened(v(0))],
        "shadow" => {
            let shadow = skydive_glass_shadow(v(0));
            let strength = skydive_glass_shadow_strength(shadow, v(1), v(2), v(3), v(4));
            vec![shadow.opacity, shadow.blur, shadow.drop, skydive_glass_shadow_reach(shadow), strength]
        }
        "blossom" => look(life, values),
        _ => panic!("unknown glass row {name}"),
    }
}

fn steps(count: u32, unit: f64) -> impl Iterator<Item = f64> {
    (0..=count).map(move |index| f64::from(index) * unit)
}

fn inputs() -> Vec<(&'static str, Vec<f64>)> {
    let mut rows = Vec::new();
    rows.extend(steps(16, 1.0 / 60.0).chain([-1.0]).map(|elapsed| ("halo", vec![elapsed])));
    for progress in steps(28, 0.05) {
        rows.push(("header", vec![progress - 0.2, 240.0, 36.0, 54.0, 0.0]));
        rows.push(("header", vec![progress - 0.2, 172.0, 27.0, 54.0, 1.0]));
    }
    for petals in steps(4, 0.25) {
        rows.push(("contour", vec![54.0, 54.0, 27.0, petals, 0.4]));
        rows.push(("contour", vec![108.0, 41.0, 20.0, petals, 0.0]));
    }
    let short = [88.0, 27.0, 13.5];
    let (long, tall) = ([240.0, 27.0, 13.5], [260.0, 60.0, 20.0]);
    rows.push(("departing", short.to_vec()));
    let still = Life::default();
    let from = call("departing", &short, &mut still.clone());
    let halfway = numbers(skydive_glass_replacement(frame(&from), size(&long), 0.6));
    for (from, to) in [(&from, long), (&from, tall), (&halfway, short)] {
        for progress in steps(11, 0.1) {
            let row = || from.iter().copied().chain(to).chain([progress]).collect::<Vec<_>>();
            rows.push(("replacement", row()));
            rows.push(("progress", row().into_iter().take(12).chain([progress / 2.0]).collect()));
        }
    }
    rows.extend([0.5, 20.0, 27.0, 60.0].map(|height| ("materialized", vec![0.25, height])));
    rows.extend(steps(8, 0.04125).chain([-1.0, 0.325]).map(|elapsed| ("landed", vec![elapsed])));
    rows.extend(steps(10, 0.1).map(|progress| ("landing", vec![progress, 140.0])));
    rows.extend(steps(10, 0.08).map(|elapsed| ("widened", vec![elapsed])));
    for (x, y) in [(120.0, 18.0), (0.0, 0.0), (120.0, 50.0), (-20.0, 20.0)] {
        rows.push(("shadow", vec![0.0, 240.0, 36.0, x, y]));
        rows.push(("shadow", vec![1.0, 54.0, 54.0, x, y]));
    }
    for step in 0..120 {
        let now = f64::from(step) / 24.0;
        let level = if (24..60).contains(&step) { 0.2 + 0.5 * (now * 7.0).sin().abs() } else { 0.01 };
        let working = step < 84;
        rows.push(("blossom", vec![now, level, 1.0, flag(working), flag(step >= 114)]));
    }
    rows
}

fn generate() -> Value {
    let mut life = Life::default();
    let rows = inputs()
        .into_iter()
        .map(|(name, values)| {
            let found: Vec<_> = call(name, &values, &mut life).into_iter().map(hex).collect();
            json!({"call": name, "in": values.into_iter().map(hex).collect::<Vec<_>>(), "out": found})
        })
        .collect::<Vec<_>>();
    json!({ "rows": rows })
}

#[test]
fn glass_fixture_replays_through_the_c_functions() {
    let fixture: Value = serde_json::from_str(&fs::read_to_string(path()).unwrap()).unwrap();
    let rows = fixture["rows"].as_array().unwrap();
    assert!(rows.len() > 280, "{}", rows.len());
    let list = |value: &Value| value.as_array().unwrap().iter().map(real).collect::<Vec<_>>();
    let mut life = Life::default();
    for (index, row) in rows.iter().enumerate() {
        let (found, expected) = (call(row["call"].as_str().unwrap(), &list(&row["in"]), &mut life), list(&row["out"]));
        assert_eq!(found.len(), expected.len(), "row {index}");
        for (place, (found, expected)) in found.iter().zip(&expected).enumerate() {
            assert!(close(*found, *expected), "row {index} {} value {place}: {found} is not {expected}", row["call"]);
        }
    }
}

#[test]
#[ignore = "writes the fixture"]
fn regenerate() {
    let rows: Vec<String> = generate()["rows"].as_array().unwrap().iter().map(|row| format!("  {row}")).collect();
    fs::write(path(), format!("{{\"rows\": [\n{}\n]}}\n", rows.join(",\n"))).unwrap();
}
