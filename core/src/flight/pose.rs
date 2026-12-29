use std::f64::consts::PI;

use super::anchor::{Anchor, Edge, ORB};
use super::clock::Clock;
use super::spring::{GLIDE, Track};
use super::{Bounds, Rect, Vector, eased};

const LONGEST_BEND: f64 = 480.0;
const HEADER: f64 = 36.0;
const DIP: f64 = -0.62;
const TILE_SPAN: f64 = 0.145;
const EDGE_REACH: f64 = 128.0;
const ORB_GROWTH: f64 = 0.020000000000000018;
const CONTENT_FROM: f64 = 0.42;
const CONTENT_SPAN: f64 = 0.41;
const BUTTON_REST: f64 = 0.0005;
pub(crate) const BLEND_SECONDS: f64 = 0.1;
const STRETCH_PER_SPEED: f64 = 0.0063;
const LONGEST_BUTTON_STRETCH: f64 = 3.0;
const LONGEST_STRETCH: f64 = 46.0;
const STRETCH_GAIN: f64 = 1.3;
const GHOST_FROM: f64 = -0.05;
const GHOST_SPAN: f64 = 0.45;
const GHOST_REST: f64 = 0.0001;

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Pose {
    pub center: Vector,
    pub width: f64,
    pub height: f64,
    pub roundness: f64,
    pub content: f64,
    pub button: bool,
    pub progress: f64,
    pub tile: f64,
    pub velocity: Vector,
    pub opacity: f64,
    pub landing: f64,
    pub glass: f64,
}

struct Softness {
    edge: f64,
    start: f64,
    span: f64,
}

const OPEN_END: Softness =
    Softness { edge: 0.04598791026026775, start: 0.00211488789010644, span: 0.24788511210989356 };
const FOLDED_END: Softness =
    Softness { edge: 0.0015237558205194097, start: 2.3218318005667795e-06, span: 0.24999767816819943 };

impl Softness {
    fn bend(&self, value: f64, room: f64, extra: f64) -> f64 {
        let slope = 1.0 / (extra * self.edge / room + 1.0);
        if value >= -self.edge {
            if value <= self.start {
                return value * slope;
            }
            if value >= 0.25 {
                return value;
            }
            let time = (value + -self.start) / self.span;
            let curve = time * time * ((time + -1.0) * self.span + (3.0 - (time + time)) * 0.25);
            return value * slope + curve * (1.0 - slope);
        }
        let limit = room / extra + slope * -self.edge;
        let past = (-self.edge - value) * slope;
        slope * -self.edge - past * limit / (past + limit)
    }
}

pub fn folded(fold: f64, width: f64) -> f64 {
    let extra = (width + -ORB).max(1.0);
    if fold < 0.5 {
        OPEN_END.bend(fold, (width * 0.1).min(32.0), extra)
    } else {
        1.0 - FOLDED_END.bend(1.0 - fold, 10.0, extra)
    }
}

pub struct Course {
    pub fold: f64,
    pub progress: f64,
    pub across: f64,
    pub speed: Vector,
}

impl Course {
    pub fn of(clock: &Clock) -> Self {
        Self {
            fold: clock.fold.progress,
            progress: clock.progress(),
            across: clock.glide.position.y - clock.pull.position.y,
            speed: clock.velocity(),
        }
    }
}

impl Pose {
    pub fn new(resting: Rect, anchor: Anchor, course: &Course, offset: Option<Track>) -> Self {
        let offset = offset.unwrap_or_default();
        if let Anchor::Materialize { .. } = anchor {
            let shown = eased(course.progress);
            let scale = shown * 0.2 + 0.8;
            return Self {
                center: resting.middle() + offset.position,
                width: scale * resting.width,
                height: scale * resting.height,
                content: 1.0,
                progress: shown,
                opacity: shown,
                glass: 1.0,
                ..Self::default()
            };
        }
        let (progress, across, speed) = (course.progress, course.across, course.speed);
        let end = anchor.rect();
        let (from, path) = (end.middle(), resting.middle() - end.middle());
        let length = path.length();
        let length = if length >= 1.0 { length } else { 1.0 };
        let wave = (if progress < 0.0 { 0.0 } else { progress.min(1.0) } * PI).sin();
        let lift = (LONGEST_BEND / length).min(1.0);
        let normal = Vector { x: path.y * lift, y: path.x * lift };
        let place = Vector {
            x: progress * path.x - across * normal.x,
            y: progress * path.y + across * normal.y,
        };
        let velocity = Vector {
            x: speed.x * path.x - speed.y * normal.x,
            y: speed.x * path.y + speed.y * normal.y,
        };

        let fold = folded(course.fold, resting.width);
        let tile = if anchor.is_screen_edge() { 0.0 } else { 1.0 - eased(progress / TILE_SPAN) };
        let orbs = ((resting.width + -ORB) / ORB).max(1.0);
        let mut roundness = eased(1.0 - (1.0 - fold) * orbs);
        let grown = roundness * ORB_GROWTH + 1.0;
        let mut scale = grown + (end.width / ORB - grown) * tile;
        if let Anchor::ScreenEdge { edge, .. } = anchor {
            let away = if edge == Edge::Bottom { path.y } else { path.x }.abs();
            let reach = if away < 1.0 { 1.0 } else { (EDGE_REACH / away).min(1.0) };
            scale *= eased(progress / reach) * 0.75 + 0.25;
        }
        let width = resting.width + fold * (ORB - resting.width);
        let height = HEADER + (ORB - HEADER) * roundness + (1.0 - roundness) * (resting.height + -HEADER);
        let mut landing = 1.0;
        if anchor.is_button() {
            let course = Track { position: Vector { x: progress, y: across }, velocity: speed, target: Vector::ZERO };
            landing = eased(course.energy(GLIDE) / BUTTON_REST);
            if resting.width == resting.height {
                roundness = 1.0;
            }
        }
        Self {
            center: from + place + offset.position,
            width: scale * width,
            height: scale * height,
            roundness,
            content: eased((CONTENT_FROM - fold) / CONTENT_SPAN),
            button: anchor.is_button(),
            progress,
            tile,
            velocity: velocity + offset.velocity,
            opacity: wave * (wave * DIP) + 1.0,
            landing,
            glass: 1.0 - tile * tile,
        }
    }

    pub fn blended(&self, next: &Self, seconds: f64) -> Self {
        let part = eased(seconds / BLEND_SECONDS);
        let kept = 1.0 - part;
        let mix = |from: f64, to: f64| from * kept + to * part;
        let mix_vector = |from: Vector, to: Vector| from.scaled(kept) + to.scaled(part);
        Self {
            center: mix_vector(self.center, next.center),
            width: mix(self.width, next.width),
            height: mix(self.height, next.height),
            progress: mix(self.progress, next.progress),
            tile: mix(self.tile, next.tile),
            velocity: mix_vector(self.velocity, next.velocity),
            opacity: mix(self.opacity, next.opacity),
            glass: mix(self.glass, next.glass),
            ..*next
        }
    }

    pub fn stretch(&self) -> Vector {
        let speed = self.velocity.length();
        let reach = speed * STRETCH_PER_SPEED;
        let longest = if self.button { LONGEST_BUTTON_STRETCH } else { LONGEST_STRETCH };
        let reach = STRETCH_GAIN * if reach < longest { reach } else { longest };
        self.velocity.scaled(reach / if speed < 1.0 { 1.0 } else { speed })
    }

    pub fn surface(&self, resting: Rect) -> Surface {
        Surface {
            scale: Vector { x: self.width / resting.width.max(1.0), y: self.height / resting.height.max(1.0) },
            opacity: self.content * self.opacity,
        }
    }
}

#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Surface {
    pub scale: Vector,
    pub opacity: f64,
}

pub fn ghost(clock: &Clock, distance: f64) -> f64 {
    let place = Track {
        position: clock.glide.position - clock.pull.position,
        velocity: clock.velocity(),
        target: Vector::ZERO,
    };
    let still = eased((place.energy(clock.landing) / GHOST_REST + -1.0) * 0.25);
    let near = eased((distance + GHOST_FROM) / GHOST_SPAN);
    (1.0 - near) * (1.0 - still)
}
