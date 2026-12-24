use std::fs;
use std::path::Path;
use std::ptr;

use SkydiveCore::composer_placement::ComposerRect;
use SkydiveCore::ffi_glass_regions::{GlassRegion, skydive_glass_hit, skydive_glass_hovers, skydive_panel_press};
use SkydiveCore::glass_regions::{GlassPoint, PanelPress};
use serde_json::Value;

fn fixture() -> Value {
    let path = Path::new(env!("CARGO_MANIFEST_DIR")).join("tests/fixtures/glass_regions/glass_regions.json");
    serde_json::from_str(&fs::read_to_string(path).unwrap()).unwrap()
}

fn reals(value: &Value) -> Vec<f64> {
    value.as_array().unwrap().iter().map(|value| value.as_f64().unwrap()).collect()
}

fn contour(region: &Value) -> Vec<GlassPoint> {
    let points = region["contour"].as_array().map_or(&[][..], Vec::as_slice);
    points.iter().map(reals).map(|point| GlassPoint { x: point[0], y: point[1] }).collect()
}

fn region(value: &Value, contour: &[GlassPoint]) -> GlassRegion {
    let frame = reals(&value["frame"]);
    let size = value.get("size").map_or(vec![0.0; 2], reals);
    GlassRegion {
        frame: ComposerRect { x: frame[0], y: frame[1], width: frame[2], height: frame[3] },
        radius: value["radius"].as_f64().unwrap(),
        contour: if contour.is_empty() { ptr::null() } else { contour.as_ptr() },
        contour_count: contour.len(),
        contour_width: size[0],
        contour_height: size[1],
        drags: value["drags"].as_bool().unwrap(),
    }
}

#[test]
fn a_click_reaches_the_topmost_glass_or_passes_through() {
    let mut rows = 0;
    for group in fixture()["hits"].as_array().unwrap() {
        let parts = group["regions"].as_array().unwrap();
        let contours: Vec<_> = parts.iter().map(contour).collect();
        let regions: Vec<_> = parts.iter().zip(&contours).map(|(part, contour)| region(part, contour)).collect();
        for point in group["points"].as_array().unwrap() {
            let (x, y) = (point[0].as_f64().unwrap(), point[1].as_f64().unwrap());
            let hit = unsafe { skydive_glass_hit(regions.as_ptr(), regions.len(), x, y, true) };
            assert_eq!((i64::from(hit.region), hit.close), (point[2].as_i64().unwrap(), point[3].as_bool().unwrap()), "{point}");
            assert_eq!(hit.drags, usize::try_from(hit.region).is_ok_and(|index| regions[index].drags), "{point}");
            assert!(!unsafe { skydive_glass_hit(regions.as_ptr(), regions.len(), x, y, false) }.close, "{point}");
            rows += 1;
        }
    }
    assert!(rows > 700, "{rows}");
}

#[test]
fn the_close_button_stays_a_little_longer_than_it_takes_to_appear() {
    let fixture = fixture();
    let header = region(&fixture["hover"]["header"], &[]);
    for row in fixture["hover"]["points"].as_array().unwrap() {
        let (x, y) = (row["x"].as_f64().unwrap(), row["y"].as_f64().unwrap());
        let found = [false, true].map(|shown| unsafe { skydive_glass_hovers(&header, x, y, shown) });
        assert_eq!(found, [row["appears"].as_bool().unwrap(), row["stays"].as_bool().unwrap()], "{row}");
    }
}

#[test]
fn a_press_ends_three_points_away_and_drags_sideways() {
    for row in fixture()["press"].as_array().unwrap() {
        let expected = PanelPress { pressed: row["pressed"].as_bool().unwrap(), drags: row["drags"].as_bool().unwrap() };
        let (dx, dy) = (row["dx"].as_f64().unwrap(), row["dy"].as_f64().unwrap());
        assert_eq!(skydive_panel_press(dx, dy, row["compact"].as_bool().unwrap()), expected, "{row}");
    }
}
