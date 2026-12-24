use std::f64::consts::TAU;

use super::keyframes::Curve;

const CONTENT_SCALE: f64 = 0.8;
const CONTENT_BLUR: f64 = 14.0;
const SLIDE_RESPONSE: f64 = 0.66;
const SHRINK_RESPONSE: f64 = 0.48;
const FADE_RESPONSE: f64 = 0.3;
const ARRIVAL_DELAY: f64 = 0.3;
const CHECKMARK: [(f64, f64); 3] = [(3.0, 10.5), (8.0, 15.5), (17.0, 4.5)];

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
#[repr(u8)]
pub enum Phase {
    Arriving,
    Shown,
    Leaving,
}

impl Phase {
    pub fn from_code(code: u8) -> Self {
        match code {
            0 => Self::Arriving,
            2 => Self::Leaving,
            _ => Self::Shown,
        }
    }
}

#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Content {
    pub scale: f64,
    pub blur: f64,
    pub opacity: f64,
    pub offset: f64,
}

const SHOWN: Content = Content { scale: 1.0, blur: 0.0, opacity: 1.0, offset: 0.0 };

fn slides(phase: Phase, returning: bool) -> bool {
    (phase == Phase::Leaving) == returning
}

#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Spring {
    pub response: f64,
    pub delay: f64,
}

pub fn content_spring(phase: Phase, returning: bool, reduce_motion: bool) -> Spring {
    if reduce_motion {
        return Spring { response: FADE_RESPONSE, delay: 0.0 };
    }
    Spring {
        response: if slides(phase, returning) { SLIDE_RESPONSE } else { SHRINK_RESPONSE },
        delay: if phase == Phase::Leaving { 0.0 } else { ARRIVAL_DELAY },
    }
}

pub fn content(phase: Phase, returning: bool, height: f64, reduce_motion: bool) -> Content {
    if phase == Phase::Shown {
        return SHOWN;
    }
    let slides = slides(phase, returning && height > 0.0);
    if reduce_motion {
        Content { opacity: 0.0, ..SHOWN }
    } else if slides {
        Content { offset: height, ..SHOWN }
    } else {
        Content { scale: CONTENT_SCALE, blur: CONTENT_BLUR, opacity: 0.0, offset: 0.0 }
    }
}

#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Timings {
    pub sky_response: f64,
    pub entrance_response: f64,
    pub entrance_lead: f64,
    pub entrance_fade: f64,
    pub entrance_distance: f64,
    pub entrance_detail: f64,
    pub entrance_line: f64,
    pub entrance_actions: f64,
    pub checkmark_response: f64,
    pub checkmark_delay: f64,
    pub checkmark_stroke: f64,
    pub button_in: f64,
    pub button_in_delay: f64,
    pub button_out: f64,
    pub arrow_duration: f64,
    pub arrow_bounce: f64,
}

pub const TIMINGS: Timings = Timings {
    sky_response: 2.5,
    entrance_response: 0.58,
    entrance_lead: 0.15,
    entrance_fade: 0.26,
    entrance_distance: 30.0,
    entrance_detail: 0.9,
    entrance_line: 0.1,
    entrance_actions: 0.55,
    checkmark_response: 0.48,
    checkmark_delay: 0.04,
    checkmark_stroke: 2.6,
    button_in: 0.18,
    button_in_delay: 0.12,
    button_out: 0.12,
    arrow_duration: 0.6,
    arrow_bounce: 0.38,
};

pub fn settle(response: f64, elapsed: f64) -> f64 {
    if response.is_nan() || response <= 0.0 || elapsed.is_nan() || elapsed == f64::INFINITY {
        return 1.0;
    }
    let phase = TAU / response * elapsed.max(0.0);
    1.0 - (1.0 + phase) * (-phase).exp()
}

pub fn checkmark(index: usize) -> (f64, f64) {
    CHECKMARK[index.min(CHECKMARK.len() - 1)]
}

#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Capsule {
    pub fill: f64,
    pub label: f64,
    pub opacity: f64,
    pub shadow: f64,
    pub filled: bool,
}

pub fn capsule(prominent: bool, enabled: bool, pressed: bool) -> Capsule {
    let filled = prominent && enabled;
    Capsule {
        fill: match (filled, enabled) {
            (true, _) => 1.0,
            (false, true) => 0.1,
            (false, false) => 0.045,
        },
        label: if enabled { 1.0 } else { 0.35 },
        opacity: if pressed { 0.8 } else { 1.0 },
        shadow: if filled { 0.3 } else { 0.0 },
        filled,
    }
}

#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Entrance {
    pub opacity: f64,
    pub offset: f64,
}

pub fn entrance(elapsed: f64, delay: f64, reduce_motion: bool) -> Entrance {
    if reduce_motion || elapsed.is_nan() {
        return Entrance { opacity: 1.0, offset: 0.0 };
    }
    let risen = settle(TIMINGS.entrance_response, elapsed - (delay - TIMINGS.entrance_lead));
    Entrance {
        opacity: Curve::EaseOut.at((elapsed - delay) / TIMINGS.entrance_fade),
        offset: TIMINGS.entrance_distance * (1.0 - risen),
    }
}

pub fn buttons(elapsed: f64, appearing: bool, reduce_motion: bool) -> f64 {
    match (reduce_motion || elapsed.is_nan(), appearing) {
        (true, _) => f64::from(u8::from(appearing)),
        (false, true) => Curve::EaseOut.at((elapsed - TIMINGS.button_in_delay) / TIMINGS.button_in),
        (false, false) => 1.0 - Curve::EaseIn.at(elapsed / TIMINGS.button_out),
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
#[repr(u8)]
pub enum Area {
    Hero,
    Landing,
    Words,
}

impl Area {
    pub fn from_code(code: u8) -> Self {
        match code {
            1 => Self::Landing,
            2 => Self::Words,
            _ => Self::Hero,
        }
    }
}

pub fn area_height(area: Area) -> f64 {
    match area {
        Area::Hero => 395.0,
        Area::Landing => 0.0,
        Area::Words => 165.0,
    }
}

pub const MOVIE_SECONDS: f64 = 0.4;
pub const WORDS_FADE: f64 = 0.84;
pub const MESSAGE_RESPONSE: f64 = 0.48;
pub const MESSAGE_RISE: f64 = 12.0;

pub fn words_shown(down: f64) -> f64 {
    ((1.0 - down) / (1.0 - WORDS_FADE)).clamp(0.0, 1.0)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn an_entrance_starts_low_and_ends_in_place() {
        assert_eq!(entrance(0.0, 0.9, false), Entrance { opacity: 0.0, offset: 30.0 });
        assert_eq!(entrance(0.75, 0.9, false), Entrance { opacity: 0.0, offset: 30.0 });
        assert!(entrance(0.9, 0.9, false).offset < 30.0);
        assert_eq!(entrance(f64::INFINITY, 0.9, false), Entrance { opacity: 1.0, offset: 0.0 });
        assert_eq!(entrance(0.0, 0.9, true), Entrance { opacity: 1.0, offset: 0.0 });
    }

    #[test]
    fn buttons_leave_before_the_next_ones_arrive() {
        assert_eq!((buttons(0.0, false, false), buttons(0.12, false, false), buttons(0.12, true, false)), (1.0, 0.0, 0.0));
        assert_eq!((buttons(0.3, true, false), buttons(0.0, true, true), buttons(0.0, false, true)), (1.0, 1.0, 0.0));
    }

    #[test]
    fn the_landing_page_arrives_in_place_and_words_fade_at_the_bottom() {
        assert_eq!(content(Phase::Arriving, false, area_height(Area::Landing), false), SHOWN);
        assert_eq!(content(Phase::Arriving, false, area_height(Area::Words), false).offset, 165.0);
        assert_eq!(content(Phase::Leaving, true, area_height(Area::Landing), false).opacity, 0.0);
        assert_eq!((words_shown(0.0), words_shown(0.84), words_shown(1.0)), (1.0, 1.0, 0.0));
        assert!((words_shown(0.92) - 0.5).abs() < 1e-12);
    }

    #[test]
    fn settle_starts_at_rest_and_never_overshoots() {
        assert_eq!((settle(0.48, 0.0), settle(0.48, -1.0), settle(0.0, 0.0)), (0.0, 0.0, 1.0));
        assert_eq!(settle(0.48, f64::INFINITY), 1.0);
        let samples: Vec<_> = (0..1000).map(|index| settle(0.48, f64::from(index) / 500.0)).collect();
        assert!(samples.windows(2).all(|pair| pair[0] <= pair[1] && pair[1] <= 1.0));
        assert!(samples[999] > 0.999_999);
    }
}
