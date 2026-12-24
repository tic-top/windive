use crate::composer_placement::critical_spring;

const LINE_HEIGHT: f64 = 36.0;
const COLLAPSED_WIDTH: f64 = 240.0;
const SHADOWS: f64 = 80.0;
const LEADING: f64 = 14.0;
const TEXT_PADDING: f64 = 2.0;
const BOX_TOP: f64 = 8.0;
const BOX_HEIGHT: f64 = 20.0;
const BOX_BELOW: f64 = 38.0;
const BUTTON_GAP: f64 = 8.0;
const BUTTON_INSET: f64 = 6.0;
const BUTTON_HEIGHT: f64 = 24.0;
const ROW_GAP: f64 = 6.0;
const RESTING_TEXT: f64 = 148.0;
const RESTING_SHARE: f64 = 0.8;
const TALLEST_TEXT: f64 = 160.0;
const TALLEST_SHARE: f64 = 0.4;
const SPRING_RESPONSE: f64 = 0.22;
const SUBMITTING: f64 = 1.25;
const REST_DISTANCE: f64 = 0.001;
const REST_SPEED: f64 = 0.01;

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct InputLayout {
    pub height: f64,
    pub text_x: f64,
    pub text_y: f64,
    pub text_width: f64,
    pub text_height: f64,
    pub buttons_right: f64,
    pub buttons_center: f64,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct InputGrowth {
    pub from: f64,
    pub to: f64,
    pub velocity: f64,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct InputGrowthSample {
    pub value: f64,
    pub velocity: f64,
    pub settled: bool,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct InputLimits {
    pub collapsed_width: f64,
    pub expanded_width: f64,
    pub collapsed_text: f64,
    pub text_height: f64,
}

pub fn limits(panel_width: f64, visible_height: f64) -> InputLimits {
    let expanded_width = (panel_width - SHADOWS).max(1.0);
    InputLimits {
        collapsed_width: expanded_width.min(COLLAPSED_WIDTH),
        expanded_width,
        collapsed_text: RESTING_TEXT * RESTING_SHARE,
        text_height: (visible_height * TALLEST_SHARE).min(TALLEST_TEXT),
    }
}

pub fn place(width: f64, buttons: f64, text_height: f64, expansion: f64) -> InputLayout {
    let beside = BUTTON_GAP + buttons + BUTTON_INSET;
    let trailing = beside + expansion * (LEADING - beside);
    let height = LINE_HEIGHT + expansion * (text_height + ROW_GAP);
    InputLayout {
        height,
        text_x: LEADING,
        text_y: BOX_TOP,
        text_width: ((width - LEADING - trailing).max(0.0) - 2.0 * TEXT_PADDING).max(0.0),
        text_height: (height - BOX_BELOW).max(BOX_HEIGHT),
        buttons_right: width - BUTTON_INSET,
        buttons_center: height - BUTTON_INSET - BUTTON_HEIGHT / 2.0,
    }
}

pub fn spring_response(submitting: bool) -> f64 {
    if submitting { SPRING_RESPONSE * SUBMITTING } else { SPRING_RESPONSE }
}

pub fn grow(growth: InputGrowth, submitting: bool, elapsed: f64) -> InputGrowthSample {
    let offset = growth.from - growth.to;
    let (offset, velocity) = critical_spring(offset, growth.velocity, spring_response(submitting), elapsed.max(0.0));
    if !(offset.is_finite() && velocity.is_finite()) || offset.abs() < REST_DISTANCE && velocity.abs() < REST_SPEED {
        return InputGrowthSample { value: growth.to, velocity: 0.0, settled: true };
    }
    InputGrowthSample { value: growth.to + offset, velocity, settled: false }
}
