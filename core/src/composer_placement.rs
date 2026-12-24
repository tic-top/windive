use std::f64::consts::TAU;

const SIDE_MARGIN: f64 = 24.0;
const MAX_WIDTH: f64 = 509.0;
const COMPACT_HEIGHT: f64 = 116.0;
const SHADOW: f64 = 40.0;
const TOP_GAP: f64 = 12.0;
const BOTTOM_GAP: f64 = 2.0;
const REACHABLE: f64 = 12.0;
const EDGE_GAP: f64 = 20.0;
const SNAP_LIMIT: f64 = 48.0;
const SNAP_PROJECTION: f64 = 4.0 / 27.0;
const VELOCITY_WINDOW: f64 = 0.05;
const MINIMUM_STEP: f64 = 0.001;
const SPRING_RESPONSE: f64 = 0.38;
const SPRING_REST: f64 = 0.5;

#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct ComposerRect {
    pub x: f64,
    pub y: f64,
    pub width: f64,
    pub height: f64,
}

impl ComposerRect {
    fn max_x(self) -> f64 {
        self.x + self.width
    }

    fn max_y(self) -> f64 {
        self.y + self.height
    }
}

#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct ComposerScreen {
    pub frame: ComposerRect,
    pub visible: ComposerRect,
    pub safe_top: f64,
    pub top_offset: f64,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Placement {
    pub offset_x: f64,
    pub y: f64,
    pub width: f64,
    pub height: f64,
    pub drag_min: f64,
    pub drag_max: f64,
    pub left: f64,
    pub center: f64,
    pub right: f64,
}

#[repr(i32)]
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Anchor {
    Left = 0,
    Center = 1,
    Right = 2,
}

impl Anchor {
    pub fn from_raw(raw: i32) -> Option<Anchor> {
        [Anchor::Left, Anchor::Center, Anchor::Right].into_iter().find(|anchor| *anchor as i32 == raw)
    }
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct ComposerDrag {
    pub translation: f64,
    pub velocity: f64,
    pub time: f64,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Glide {
    pub offset: f64,
    pub settled: bool,
}

pub fn place(screen: ComposerScreen, content_width: f64, height: Option<f64>) -> Placement {
    let visible = screen.visible;
    let width = (visible.width - SIDE_MARGIN).clamp(1.0, MAX_WIDTH);
    let half = content_width.min((width - 2.0 * SHADOW).max(1.0)) * 0.5;
    let overhang = (half - REACHABLE).max(0.0);
    let margin = (half + EDGE_GAP).min(visible.width * 0.5);
    let left = visible.x + margin;
    let right = visible.max_x() - margin;
    let center = right.min(left.max(screen.frame.x + screen.frame.width * 0.5));
    let top = (screen.frame.max_y() - screen.safe_top).min(visible.max_y());
    let floor = visible.y + BOTTOM_GAP - SHADOW;
    let height = (top - TOP_GAP + SHADOW - floor).min(height.unwrap_or(COMPACT_HEIGHT));
    let y = (top - screen.top_offset + SHADOW).max(floor + height) - height;
    Placement {
        offset_x: width * -0.5,
        y,
        width,
        height,
        drag_min: visible.x - overhang,
        drag_max: visible.max_x() + overhang,
        left,
        center,
        right,
    }
}

pub fn snap(from: Anchor, placement: Placement, start: f64, drag: ComposerDrag) -> Anchor {
    settle(from, placement, start + drag.translation, thrown(drag))
}

pub fn thrown(drag: ComposerDrag) -> f64 {
    drag.translation + drag.velocity * SNAP_PROJECTION
}

pub fn settle(from: Anchor, placement: Placement, x: f64, thrown: f64) -> Anchor {
    let Placement { left, center, right, .. } = placement;
    if x < left {
        return Anchor::Left;
    }
    if x > right {
        return Anchor::Right;
    }
    let leftward = ((center - left) * 0.5).min(SNAP_LIMIT);
    let rightward = ((right - center) * 0.5).min(SNAP_LIMIT);
    match from {
        Anchor::Center if thrown < 0.0 && leftward <= -thrown => Anchor::Left,
        Anchor::Center if thrown > 0.0 && rightward <= thrown => Anchor::Right,
        Anchor::Center => Anchor::Center,
        Anchor::Left if thrown <= 0.0 || leftward > thrown => Anchor::Left,
        Anchor::Left if center + rightward <= x => Anchor::Right,
        Anchor::Left => Anchor::Center,
        Anchor::Right if thrown >= 0.0 || rightward > -thrown => Anchor::Right,
        Anchor::Right if x > center - leftward => Anchor::Center,
        Anchor::Right => Anchor::Left,
    }
}

pub fn drag(last: ComposerDrag, translation: f64, time: f64) -> ComposerDrag {
    let step = (time - last.time).max(MINIMUM_STEP);
    let speed = (translation - last.translation) / step;
    let blend = 1.0 - (step / -VELOCITY_WINDOW).exp();
    ComposerDrag { translation, velocity: last.velocity + (speed - last.velocity) * blend, time }
}

pub(crate) fn critical_spring(offset: f64, velocity: f64, response: f64, elapsed: f64) -> (f64, f64) {
    let rate = TAU / response;
    let pull = velocity + rate * offset;
    let fade = (-rate * elapsed).exp();
    ((offset + pull * elapsed) * fade, (velocity - rate * pull * elapsed) * fade)
}

pub fn glide(offset: f64, velocity: f64, elapsed: f64, scale: f64) -> Glide {
    let limit = TAU * offset.abs() / SPRING_RESPONSE;
    let velocity = if offset >= 0.0 { velocity.max(-limit) } else { velocity.min(limit) };
    let elapsed = elapsed.max(0.0);
    let (remaining, _) = critical_spring(offset, velocity, SPRING_RESPONSE, elapsed);
    if offset == 0.0 || scale * remaining.abs() < SPRING_REST {
        return Glide { offset: 0.0, settled: true };
    }
    Glide { offset: remaining, settled: false }
}
