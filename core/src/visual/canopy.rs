use std::f64::consts::FRAC_PI_2;

use super::mix;

pub const CELLS: usize = 7;
pub const RIBS: usize = CELLS + 1;
pub const STEPS: usize = 9;
pub const WIDTH: f64 = 320.0;
pub const HEIGHT: f64 = 224.0;
pub const ABOVE_ICON: f64 = 112.0;
const HARNESS: f64 = 188.0;
const LINES: f64 = 96.0;
const PACKED_WIDTH: f64 = 16.0;
const FULL_WIDTH: f64 = 134.0;
const PACKED_DOME: f64 = 10.0;
const FULL_DOME: f64 = 68.0;
const HEM_BOW: f64 = 16.0;
const SCALLOP: f64 = 9.0;
const DRIFT: f64 = 24.0;
const TILT: f64 = 14.0;
const FLUTTER: f64 = 2.5;
const FLUTTER_SPEED: f64 = 5.2;

type Point = [f64; 2];

#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Canopy {
    pub ribs: [[Point; STEPS]; RIBS],
    pub hems: [Point; CELLS],
    pub harness: Point,
    pub visible: bool,
}

pub fn canopy(seconds: f64, wind: f64, lift: f64, inflation: f64) -> Canopy {
    let half = mix(PACKED_WIDTH, FULL_WIDTH, inflation).max(0.0);
    let dome = mix(PACKED_DOME, FULL_DOME, inflation).max(0.0);
    let centre = WIDTH / 2.0 + DRIFT * wind * lift;
    let hem = HARNESS - LINES * lift;
    let crown = hem - dome;
    let across = |rib: f64| rib / CELLS as f64 * 2.0 - 1.0;
    let edge = |along: f64| {
        let flutter = FLUTTER * inflation * (seconds * FLUTTER_SPEED + along * 3.0).sin();
        [centre + half * along, hem + HEM_BOW * inflation * along * along + TILT * wind * along + flutter]
    };
    let ribs = std::array::from_fn(|rib| {
        let [x, y] = edge(across(rib as f64));
        std::array::from_fn(|step| {
            let (sine, cosine) = (step as f64 / (STEPS - 1) as f64 * FRAC_PI_2).sin_cos();
            [centre + (x - centre) * sine, y + (crown - y) * cosine]
        })
    });
    let hems = std::array::from_fn(|cell| {
        let [x, y] = edge(across(cell as f64 + 0.5));
        [x, y - 2.0 * SCALLOP * inflation]
    });
    Canopy { ribs, hems, harness: [WIDTH / 2.0, HARNESS], visible: lift > 0.0 }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_canopy_opens_rises_and_leans_with_the_wind() {
        let span = |canopy: &Canopy| canopy.ribs[RIBS - 1][STEPS - 1][0] - canopy.ribs[0][STEPS - 1][0];
        let packed = canopy(0.0, 0.0, 0.5, 0.0);
        let open = canopy(0.0, 0.0, 1.0, 1.0);
        assert!(!canopy(0.0, 0.0, 0.0, 0.0).visible && packed.visible);
        assert!(span(&open) > 4.0 * span(&packed) && open.ribs[3][0][1] < packed.ribs[3][0][1]);
        assert!(canopy(0.0, 0.4, 1.0, 1.0).ribs[3][0][0] > open.ribs[3][0][0]);
        assert!(open.ribs.iter().flatten().all(|[x, y]| (0.0..=WIDTH).contains(x) && (0.0..=HEIGHT).contains(y)));
    }

    #[test]
    fn every_rib_starts_at_the_same_crown() {
        let shown = canopy(1.0, 0.2, 1.0, 0.8);
        assert!(shown.ribs.iter().all(|rib| (rib[0][0] - shown.ribs[0][0][0]).abs() < 1e-9 && (rib[0][1] - shown.ribs[0][0][1]).abs() < 1e-9));
    }
}
