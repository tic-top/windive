use super::keyframes::{Curve, Key, Track, arriving, cubic, leaving, line, spring};

pub const START_DELAY: f64 = 0.3;
const DROP: f64 = 280.0;
const LAND: f64 = 6.2;
const MESSAGE_AT: f64 = 0.26;
const SKY_FADE: f64 = 0.13;
const ICON: f64 = 106.0;
const APPROACH_FROM: f64 = 119.0;
const SWAY: f64 = 18.0;
const LINES_SLACK: f64 = 0.66;
const CANOPY_SLACK: f64 = 0.7;

const ICON_TRACK: Track<'static> = Track {
    from: -255.0,
    keys: &[
        cubic(-156.0, 0.3),
        cubic(0.0, 0.29),
        arriving(92.0, 0.26, 0.0),
        arriving(53.0, 0.48, 0.0),
        arriving(74.0, 2.45, 0.0),
        cubic(46.0, 0.75),
        arriving(-34.0, 0.99, 0.0),
        spring(0.0, 0.68, 0.55, 0.3),
    ],
};
const WIND_TRACK: Track<'static> = Track {
    from: 0.0,
    keys: &[
        arriving(0.44, 0.91, 0.0),
        arriving(-0.31, 1.76, 0.0),
        cubic(-0.18, 1.13),
        arriving(0.26, 0.79, 0.0),
        arriving(0.0, 0.95, 0.0),
    ],
};
const BANK_TRACK: Track<'static> = Track {
    from: 4.0,
    keys: &[
        cubic(0.0, 0.62),
        arriving(-5.5, 0.56, 0.0),
        arriving(2.6, 1.77, 0.0),
        cubic(1.7, 0.96),
        arriving(-3.0, 0.99, 0.0),
        arriving(0.0, 0.64, 0.0),
    ],
};
const DESCENT_TRACK: Track<'static> =
    Track { from: 0.0, keys: &[leaving(0.13, 0.9, 0.0), cubic(0.85, 3.8), arriving(1.0, 1.1, 0.0)] };
const DOCK_TRACK: Track<'static> =
    Track { from: DROP, keys: &[line(DROP, 4.25, Curve::Straight), line(0.0, 1.46, Curve::EaseOut)] };
const APPROACH_TRACK: [Key; 2] = [line(0.0, 3.93, Curve::Straight), line(1.0, 1.65, Curve::EaseInOut)];
const LANDED_TRACK: [Key; 2] = [line(0.0, 5.55, Curve::Straight), line(1.0, 0.38, Curve::EaseInOut)];
const LINES_TRACK: [Key; 2] = [line(0.0, 0.45, Curve::Straight), line(1.0, 0.3, Curve::EaseOut)];
const CANOPY_TRACK: [Key; 2] = [line(0.0, 0.54, Curve::Straight), spring(1.0, 0.76, 0.52, 0.41)];

#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Flight {
    pub icon_offset: f64,
    pub wind: f64,
    pub bank: f64,
    pub descent: f64,
    pub dock_offset: f64,
    pub approach: f64,
    pub landed: f64,
    pub seconds: f64,
    pub lines: f64,
    pub canopy: f64,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Stage {
    pub icon_x: f64,
    pub icon_y: f64,
    pub icon_scale: f64,
    pub icon_turn: f64,
    pub sky_opacity: f64,
    pub sky_anchor: f64,
    pub lift: f64,
    pub inflation: f64,
    pub canopy_opacity: f64,
    pub message: bool,
    pub settled: bool,
}

const RESTING: Flight = Flight {
    icon_offset: 0.0,
    wind: 0.0,
    bank: 0.0,
    descent: 1.0,
    dock_offset: 0.0,
    approach: 1.0,
    landed: 1.0,
    seconds: LAND,
    lines: 0.0,
    canopy: 0.0,
};

pub fn flight(elapsed: f64, reduce_motion: bool) -> Flight {
    if reduce_motion || elapsed.is_nan() {
        return RESTING;
    }
    let time = elapsed - START_DELAY;
    let rising = |keys| Track { from: 0.0, keys }.at(time);
    Flight {
        icon_offset: ICON_TRACK.at(time),
        wind: WIND_TRACK.at(time),
        bank: BANK_TRACK.at(time),
        descent: DESCENT_TRACK.at(time),
        dock_offset: DOCK_TRACK.at(time),
        approach: rising(&APPROACH_TRACK),
        landed: rising(&LANDED_TRACK),
        seconds: time.clamp(0.0, LAND),
        lines: rising(&LINES_TRACK),
        canopy: rising(&CANOPY_TRACK),
    }
}

pub fn stage(flight: &Flight, tile: f64) -> Stage {
    let Flight { icon_offset, wind, bank, descent, approach, landed, seconds, lines, canopy, .. } = *flight;
    let flying = 1.0 - landed;
    Stage {
        icon_x: APPROACH_FROM * approach + SWAY * wind,
        icon_y: icon_offset,
        icon_scale: 1.0 - approach * (1.0 - tile / ICON),
        icon_turn: bank,
        sky_opacity: (descent / SKY_FADE).min(1.0),
        sky_anchor: descent,
        lift: lines * (1.0 - LINES_SLACK * landed),
        inflation: canopy * (1.0 - CANOPY_SLACK * landed),
        canopy_opacity: flying,
        message: descent >= MESSAGE_AT,
        settled: seconds >= LAND,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_flight_waits_falls_and_settles_on_the_tile() {
        assert_eq!(flight(0.0, false), flight(0.3, false));
        let start = stage(&flight(0.0, false), 62.0);
        assert_eq!((start.icon_x, start.icon_y, start.sky_opacity, start.message, start.settled), (0.0, -255.0, 0.0, false, false));
        let end = flight(6.5, false);
        let shown = stage(&end, 62.0);
        assert!(shown.settled && shown.message && shown.canopy_opacity == 0.0 && shown.icon_y.abs() < 0.02);
        assert_eq!((shown.icon_x, shown.icon_scale, end.dock_offset), (119.0, 1.0 - (1.0 - 62.0 / 106.0), 0.0));
    }

    #[test]
    fn reduced_motion_shows_the_landed_icon_at_once() {
        let still = stage(&flight(0.0, true), 62.0);
        assert!(still.settled && still.message && still.icon_y == 0.0 && still.canopy_opacity == 0.0);
    }
}
