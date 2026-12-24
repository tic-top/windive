use std::fs;
use std::path::{Path, PathBuf};

use SkydiveCore::ffi_submit::{
    skydive_submit_contour, skydive_submit_droplet, skydive_submit_duration, skydive_submit_header_edge,
    skydive_submit_ink, skydive_submit_ink_blur, skydive_submit_ink_duration, skydive_submit_ink_layout, skydive_submit_motion,
};
use SkydiveCore::ffi_visual::Point;
use SkydiveCore::submit::ink::Layout;
use SkydiveCore::submit::outline::POINTS;
use serde_json::{Value, json};

const MAX_ULP: f64 = 64.0;
const MIN_SCALE: f64 = 64.0;
const PIXEL_WIDTH: u32 = 60;
const PIXEL_HEIGHT: u32 = 32;

fn path() -> PathBuf {
    Path::new(env!("CARGO_MANIFEST_DIR")).join("tests/fixtures/composer_submit/composer_submit.json")
}

fn hex(value: f64) -> Value {
    json!(format!("0x{:016x}", value.to_bits()))
}

fn real(value: &Value) -> f64 {
    let text = value.as_str().expect("double as \"0x…\"");
    f64::from_bits(u64::from_str_radix(text.trim_start_matches("0x"), 16).unwrap())
}

fn encode(bytes: &[u8]) -> Value {
    json!(bytes.iter().map(|byte| format!("{byte:02x}")).collect::<String>())
}

fn decode(value: &Value) -> Vec<u8> {
    let text = value.as_str().unwrap();
    (0..text.len()).step_by(2).map(|at| u8::from_str_radix(&text[at..at + 2], 16).unwrap()).collect()
}

fn close(found: f64, expected: f64) -> bool {
    if cfg!(target_vendor = "apple") {
        return found.to_bits() == expected.to_bits();
    }
    let scale = expected.abs().max(MIN_SCALE);
    (found - expected).abs() <= MAX_ULP * (scale.next_up() - scale)
}

fn same_bytes(found: &Value, expected: &Value) -> bool {
    let (found, expected) = (decode(found), decode(expected));
    let slack = u8::from(!cfg!(target_vendor = "apple"));
    found.len() == expected.len() && found.iter().zip(&expected).all(|(found, expected)| found.abs_diff(*expected) <= slack)
}

fn same(found: &Value, expected: &Value) -> bool {
    match (found, expected) {
        (Value::Object(found), Value::Object(expected)) => {
            found.len() == expected.len()
                && found.iter().all(|(key, value)| expected.get(key).is_some_and(|other| same(value, other)))
        }
        (Value::Array(found), Value::Array(expected)) => {
            found.len() == expected.len() && found.iter().zip(expected).all(|(found, expected)| same(found, expected))
        }
        (Value::String(found_text), Value::String(expected_text)) => {
            if found_text.starts_with("0x") && expected_text.starts_with("0x") {
                close(real(found), real(expected))
            } else {
                same_bytes(found, expected)
            }
        }
        _ => found == expected,
    }
}

fn duration_row(animation: u8) -> Value {
    json!({"animation": animation, "duration": hex(skydive_submit_duration(animation)),
           "inkDuration": hex(skydive_submit_ink_duration(animation))})
}

fn layout_row([header_width, header_height, left, text_right, text_height, line_height, scale]: [f64; 7]) -> Value {
    let layout = skydive_submit_ink_layout(header_width, header_height, left, text_right, text_height, line_height, scale);
    json!({"headerWidth": hex(header_width), "headerHeight": hex(header_height), "left": hex(left),
           "textRight": hex(text_right), "textHeight": hex(text_height), "lineHeight": hex(line_height), "scale": hex(scale),
           "widthScale": hex(layout.width_scale), "top": hex(layout.top),
           "pixelWidth": layout.pixel_width, "pixelHeight": layout.pixel_height})
}

fn motion_row(animation: u8, elapsed: f64) -> Value {
    let motion = skydive_submit_motion(animation, elapsed);
    json!({"animation": animation, "elapsed": hex(elapsed), "pressScale": hex(motion.press_scale),
           "activityScale": hex(motion.activity_scale), "activityShift": hex(motion.activity_shift),
           "inkTime": hex(motion.ink_time), "inkBlur": hex(motion.ink_blur), "inkOpacity": hex(motion.ink_opacity),
           "showsInk": motion.shows_ink, "showsEditor": motion.shows_editor, "settled": motion.settled})
}

fn droplet_row(elapsed: f64) -> Value {
    let droplet = skydive_submit_droplet(elapsed);
    json!({"elapsed": hex(elapsed), "top": hex(droplet.top), "radius": hex(droplet.radius),
           "petals": hex(droplet.petals), "turn": hex(droplet.turn), "lift": hex(droplet.lift), "gap": hex(droplet.gap),
           "visible": droplet.visible, "attached": droplet.attached, "settled": droplet.settled})
}

fn outline_row(elapsed: f64, inset: f64) -> Value {
    let droplet = skydive_submit_droplet(elapsed);
    let mut points = [Point { x: 0.0, y: 0.0 }; POINTS];
    let mut flat = |header: bool| {
        let trace = if header { skydive_submit_header_edge } else { skydive_submit_contour };
        let count = unsafe { trace(&droplet, inset, points.as_mut_ptr(), POINTS) };
        points[..count].iter().step_by(7).flat_map(|point| [hex(point.x), hex(point.y)]).collect::<Vec<_>>()
    };
    json!({"elapsed": hex(elapsed), "inset": hex(inset), "header": flat(true), "droplet": flat(false)})
}

fn source() -> Vec<u8> {
    let mut image = vec![0; (PIXEL_WIDTH * PIXEL_HEIGHT * 4) as usize];
    for row in 4..14_usize {
        for column in 4..50_usize {
            let value = (column * 37 + row * 91) % 256;
            if value > 90 {
                let start = (row * PIXEL_WIDTH as usize + column) * 4;
                image[start..start + 4].copy_from_slice(&[value / 2, value / 3, value / 4, value].map(|value| value as u8));
            }
        }
    }
    image
}

fn ink_row(time: f64, blur: f64, width_scale: f64, text_right: f64, source: &Value) -> Value {
    let layout = Layout {
        scale: 1.0,
        text_right,
        text_height: 10.0,
        header_height: 18.0,
        width_scale,
        left: 4.0,
        top: 4.0,
        line_height: 10.0,
        pixel_width: PIXEL_WIDTH,
        pixel_height: PIXEL_HEIGHT,
    };
    let (source, mut target) = (decode(source), vec![0; layout.bytes()]);
    let mut spare = target.clone();
    assert!(unsafe { skydive_submit_ink(&layout, time, source.as_ptr(), target.as_mut_ptr()) });
    assert!(unsafe { skydive_submit_ink_blur(PIXEL_WIDTH, PIXEL_HEIGHT, blur, target.as_mut_ptr(), spare.as_mut_ptr()) });
    json!({"time": hex(time), "blur": hex(blur), "widthScale": hex(width_scale), "textRight": hex(text_right),
           "pixels": encode(&target)})
}

fn generate() -> Value {
    let steps = |count: u32, unit: f64| (0..=count).map(move |index| f64::from(index) * unit);
    let motions: Vec<_> = (0..3)
        .flat_map(|animation| {
            [-0.5].into_iter().chain(steps(54, 1.0 / 64.0)).chain([f64::NAN]).map(move |elapsed| motion_row(animation, elapsed))
        })
        .collect();
    let traced = [0.1, 0.15, 0.2, 0.25, 0.28, 0.3, 0.33, 0.42, 0.6, 1.0, 3.0];
    let droplets: Vec<_> = steps(75, 1.0 / 64.0).chain(traced).chain([7.0, 1000.0, f64::NAN]).map(droplet_row).collect();
    let outlines: Vec<_> = traced
        .into_iter()
        .flat_map(|elapsed| [0.0, 1.0].map(|inset| outline_row(elapsed, inset)))
        .collect();
    let source = encode(&source());
    let inks: Vec<_> = [
        (0.0, 0.0, 1.0, 50.0),
        (70.0, 0.0, 1.0, 50.0),
        (120.0, 0.0, 0.9, 50.0),
        (150.0, 0.0, 1.0, 34.0),
        (150.0, 0.0, 1.0, 22.0),
        (180.0, 0.0, 1.0, 50.0),
        (205.0, 0.0, 1.0, 50.0),
        (70.0, 0.4, 1.0, 50.0),
        (205.0, 2.4, 1.0, 50.0),
    ]
        .into_iter()
        .map(|(time, blur, scale, right)| ink_row(time, blur, scale, right, &source))
        .collect();
    let durations: Vec<_> = (0..3).map(duration_row).collect();
    let layouts = [
        [240.0, 36.0, 14.0, 200.0, 16.0, 16.0, 2.0],
        [240.0, 36.0, 14.0, 200.0, 80.0, 17.0, 1.25],
        [172.0, 27.0, 14.0, 120.0, 15.0, 15.0, 1.5],
        [173.0, 27.0, 14.0, 120.0, 15.0, 15.0, 1.5],
    ]
    .map(layout_row);
    json!({"durations": durations, "layouts": layouts, "motions": motions, "droplets": droplets, "outlines": outlines, "source": source, "inks": inks})
}

fn replay(row: &Value, section: &str, source: &Value) -> Value {
    let double = |key: &str| real(&row[key]);
    match section {
        "durations" => duration_row(row["animation"].as_u64().unwrap() as u8),
        "layouts" => layout_row(
            ["headerWidth", "headerHeight", "left", "textRight", "textHeight", "lineHeight", "scale"].map(double),
        ),
        "motions" => motion_row(row["animation"].as_u64().unwrap() as u8, double("elapsed")),
        "droplets" => droplet_row(double("elapsed")),
        "outlines" => outline_row(double("elapsed"), double("inset")),
        "inks" => ink_row(double("time"), double("blur"), double("widthScale"), double("textRight"), source),
        _ => panic!("unknown section {section}"),
    }
}

#[test]
fn replays_through_the_c_abi() {
    let fixture: Value = serde_json::from_str(&fs::read_to_string(path()).unwrap()).unwrap();
    let mut rows = 0;
    for (section, value) in fixture.as_object().unwrap() {
        for row in value.as_array().into_iter().flatten() {
            let found = replay(row, section, &fixture["source"]);
            assert!(same(&found, row), "{section}: {found} is not {row}");
            rows += 1;
        }
    }
    assert!(rows > 280, "{rows}");
}

#[test]
#[ignore]
fn regenerate() {
    fs::write(path(), serde_json::to_string_pretty(&generate()).unwrap() + "\n").unwrap();
}
