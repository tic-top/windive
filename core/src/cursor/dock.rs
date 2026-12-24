use super::motion::Frame;
use super::{Vector, smooth};

const TIP: Vector = Vector { x: 4.437333333333334, y: 4.766666666666667 };
const HIDDEN_WITHIN: f64 = 10.0;
const SHOWN_OVER: f64 = 28.0;
pub const SHOWN_BEYOND: f64 = HIDDEN_WITHIN + SHOWN_OVER;
const NESTED_WITHIN: f64 = 18.0;
const LEFT_BEYOND: f64 = 60.0;
const NESTED_SCALE: f64 = 1.04;
const SHADOW_OPACITY: f64 = 0.34;
const NEARBY: f64 = 64.0;
const VEIL_START: f64 = 0.582;
const VEIL_MIDDLE: f64 = 0.661;
const VEIL_END: f64 = 0.623;
pub const GHOST_OPACITY: f64 = 0.24;
const VOICE_REST_SECONDS: f64 = 60.0;
const OTHER_REST_SECONDS: f64 = 5.0;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Crossing {
    Departure,
    Arrival,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Mode {
    Voice,
    Text,
    Stopped,
    Other,
}

impl From<u8> for Mode {
    fn from(code: u8) -> Self {
        match code {
            0 => Self::Voice,
            1 => Self::Text,
            2 => Self::Stopped,
            _ => Self::Other,
        }
    }
}

pub fn rests_after(mode: Mode) -> Option<f64> {
    match mode {
        Mode::Voice => Some(VOICE_REST_SECONDS),
        Mode::Text => None,
        Mode::Stopped => Some(0.0),
        Mode::Other => Some(OTHER_REST_SECONDS),
    }
}

pub fn veil(shown: f64, solid: bool) -> [f64; 3] {
    let kept = if solid { 1.0 } else { shown };
    [VEIL_START, VEIL_MIDDLE, VEIL_END].map(|opacity| (1.0 - opacity) * kept + opacity)
}

pub fn yields(mode: Mode, cursor: Vector, before: Vector, user: Vector) -> bool {
    let distance = (user - cursor).length();
    matches!(mode, Mode::Voice | Mode::Other) && distance <= NEARBY && distance < (before - cursor).length()
}

pub fn berth(center: Vector) -> Vector {
    center - TIP
}

#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Nested {
    pub shown: f64,
    pub turn: f64,
    pub shadow: f64,
    pub contact: Option<Vector>,
    pub entering: bool,
    pub crossing: Option<Crossing>,
}

impl Nested {
    fn away() -> Self {
        Self { shown: 1.0, turn: 1.0, shadow: SHADOW_OPACITY, contact: None, entering: false, crossing: None }
    }
}

pub fn nest(frame: &mut Frame, crossing: Option<Crossing>, dock: Option<Vector>) -> Nested {
    let (Some(crossing), Some(dock)) = (crossing, dock) else { return Nested::away() };
    let contact = frame.position - dock;
    let distance = contact.length();
    let shown = smooth((distance - HIDDEN_WITHIN) / SHOWN_OVER);
    let gone = distance > LEFT_BEYOND || (!frame.is_animating && shown == 1.0);
    let entering = crossing == Crossing::Arrival;
    let nested = if !entering && gone {
        Nested::away()
    } else {
        Nested {
            shown,
            turn: shown,
            shadow: shown * SHADOW_OPACITY,
            contact: Some(contact),
            entering,
            crossing: Some(crossing),
        }
    };
    let docked = 1.0 - smooth(distance / NESTED_WITHIN);
    let free = 1.0 - docked;
    let lean = (1.0 - nested.shown) * (free * frame.morph).min(1.0);
    frame.position = frame.position + TIP.scaled(lean);
    frame.morph *= free;
    frame.tucked *= free;
    frame.press *= free;
    frame.stretch *= free;
    frame.scale = docked * NESTED_SCALE + free * frame.scale;
    Nested { turn: nested.turn * free, ..nested }
}

#[cfg(test)]
mod tests {
    use super::*;

    const DOCK: Vector = Vector { x: 100.0, y: 40.0 };

    fn at(distance: f64, is_animating: bool) -> Frame {
        Frame { position: DOCK + Vector { x: distance, y: 0.0 }, is_animating, morph: 1.0, scale: 1.0, ..Frame::default() }
    }

    #[test]
    fn arriving_cursors_fade_into_the_dock_and_stay() {
        let mut docked = at(0.0, false);
        let nested = nest(&mut docked, Some(Crossing::Arrival), Some(DOCK));
        assert_eq!((nested.shown, nested.turn, nested.crossing), (0.0, 0.0, Some(Crossing::Arrival)));
        assert_eq!((docked.position, docked.morph, docked.scale), (DOCK, 0.0, NESTED_SCALE));
        assert_eq!(nest(&mut at(200.0, true), Some(Crossing::Arrival), Some(DOCK)).crossing, Some(Crossing::Arrival));
    }

    #[test]
    fn the_arrow_turns_solid_as_it_leaves() {
        assert_eq!(veil(0.0, false), [0.582, 0.661, 0.623]);
        assert_eq!(veil(1.0, false), [1.0; 3]);
        assert_eq!(veil(0.0, true), [1.0; 3]);
        assert!((veil(0.5, false)[1] - 0.8305).abs() < 1e-12);
    }

    #[test]
    fn departures_end_past_the_edge_or_at_rest_outside() {
        let leaves = |distance, animating| nest(&mut at(distance, animating), Some(Crossing::Departure), Some(DOCK)).crossing;
        assert_eq!(leaves(60.1, true), None);
        assert_eq!(leaves(60.0, true), Some(Crossing::Departure));
        assert_eq!(leaves(38.0, false), None);
        assert_eq!(leaves(37.0, false), Some(Crossing::Departure));
    }

    #[test]
    fn the_cursor_yields_only_to_a_user_who_comes_closer() {
        let user = |distance: f64| DOCK + Vector { x: distance, y: 0.0 };
        for mode in [Mode::Voice, Mode::Other] {
            assert!(yields(mode, DOCK, user(65.0), user(64.0)));
            assert!(!yields(mode, DOCK, user(66.0), user(64.1)));
            assert!(!yields(mode, DOCK, user(20.0), user(20.0)));
            assert!(!yields(mode, DOCK, user(20.0), user(21.0)));
        }
        for mode in [Mode::Text, Mode::Stopped] {
            assert!(!yields(mode, DOCK, user(65.0), user(64.0)));
        }
    }

    #[test]
    fn voice_rests_after_a_minute_and_stopped_work_at_once() {
        assert_eq!([Mode::Voice, Mode::Text, Mode::Stopped, Mode::Other].map(rests_after), [Some(60.0), None, Some(0.0), Some(5.0)]);
    }
}
