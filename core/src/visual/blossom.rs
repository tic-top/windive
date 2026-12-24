use std::cmp::Ordering;
use std::f64::consts::{PI, TAU};

use super::{remainder, sine_and_cosine};
use crate::motion::ease_smoothstep;

pub const WALL_POINTS: usize = 48;

const ENTERING_DEPTH: f64 = -0.2;
const LEAVING_DEPTH: f64 = 0.17;
const DENT_WIDTH: f64 = 0.48;
const ORB_RADIUS: f64 = 23.0;
const ENTERED: f64 = -6.0;
const LEFT: f64 = 6.0;
const REACH: f64 = 19.0;
const RELEASED_FREQUENCY: f64 = 30.439999999999998;
const RELEASED_DAMPING: f64 = 27.761279999999996;
const HELD_FREQUENCY: f64 = 105.0;
const HELD_DAMPING: f64 = 178.5;
const RELEASE_KICK: f64 = 1.5;
const REST: f64 = 0.001;
const STEPS_PER_SECOND: f64 = 360.0;
const LONGEST_STEP: f64 = 0.5;

pub const LOBE_PHASE: f64 = 0.23;
const LOBE_DISTANCE: f64 = 0.535;
const LOBE_RADIUS_SQUARED: f64 = 0.216_224_999_999_999_97;
const POINT_SPACING: f64 = 7.0;
const LEAST_POINTS_PER_LOBE: f64 = 28.0;
const LOBES: usize = 6;
const DENT_SCALE: f64 = 28.0;

#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Wall {
    pub position: [f64; WALL_POINTS],
    pub velocity: [f64; WALL_POINTS],
    pub target: [f64; WALL_POINTS],
    pub x: f64,
    pub y: f64,
    pub touching: bool,
    pub entering: bool,
    pub moving: bool,
}

const FLAT: [f64; WALL_POINTS] = [0.0; WALL_POINTS];

impl Default for Wall {
    fn default() -> Self {
        Self {
            position: FLAT,
            velocity: FLAT,
            target: FLAT,
            x: 0.0,
            y: 0.0,
            touching: false,
            entering: false,
            moving: false,
        }
    }
}

fn dent(entering: bool, x: f64, y: f64, strength: f64) -> [f64; WALL_POINTS] {
    let direction = y.atan2(x);
    let depth = if entering { ENTERING_DEPTH } else { LEAVING_DEPTH } * strength;
    std::array::from_fn(|index| {
        let angle = (index as f64 + index as f64) * PI / WALL_POINTS as f64 - direction;
        let distance = remainder(angle, TAU) / DENT_WIDTH;
        (-(distance * distance)).exp() * depth
    })
}

fn crossed(entering: bool, distance: f64) -> bool {
    if entering {
        distance.partial_cmp(&ENTERED) != Some(Ordering::Greater)
    } else {
        distance.partial_cmp(&LEFT) != Some(Ordering::Less)
    }
}

impl Wall {
    pub fn touch(&mut self, contact: Option<(f64, f64)>, entering: bool) {
        let previous = self.touching.then_some((self.x, self.y));
        self.touching = contact.is_some();
        (self.x, self.y) = contact.unwrap_or_default();
        self.entering = entering;
        self.target = FLAT;
        if let Some((x, y)) = contact {
            let distance = x.hypot(y) - ORB_RADIUS;
            if crossed(entering, distance) {
                self.release(previous, (x, y), entering);
            } else {
                let toward = if entering { -distance } else { distance };
                let strength = ease_smoothstep((toward / REACH + 1.0).clamp(0.0, 1.0));
                if strength > 0.0 {
                    self.target = dent(entering, x, y, strength);
                }
            }
        }
        self.moving = self.position != self.target || self.velocity != FLAT;
    }

    fn release(&mut self, previous: Option<(f64, f64)>, contact: (f64, f64), entering: bool) {
        let Some(previous) = previous else { return };
        let before = previous.0.hypot(previous.1) - ORB_RADIUS;
        if crossed(entering, before) {
            return;
        }
        let (x, y) = if entering { previous } else { contact };
        let side = if entering { -1.0 } else { 1.0 };
        for (index, depth) in dent(entering, x, y, 1.0).into_iter().enumerate() {
            let missing = depth.abs() - (side * self.position[index]).max(0.0);
            if missing > REST {
                let kick = missing * RELEASED_FREQUENCY * RELEASE_KICK;
                self.velocity[index] = side * (side * self.velocity[index]).max(kick);
            }
        }
    }

    pub fn advance(&mut self, seconds: f64) {
        if !self.moving || seconds <= 0.0 || seconds.is_nan() {
            return;
        }
        if seconds > LONGEST_STEP {
            return self.settle();
        }
        let steps = (seconds * STEPS_PER_SECOND).ceil();
        let step = seconds / steps;
        let released = self.target == FLAT;
        let (frequency, damping) =
            if released { (RELEASED_FREQUENCY, RELEASED_DAMPING) } else { (HELD_FREQUENCY, HELD_DAMPING) };
        for _ in 0..steps as usize {
            self.integrate(step, frequency * frequency, damping);
        }
        let still = (0..WALL_POINTS).all(|index| {
            (self.position[index] - self.target[index]).abs() + self.velocity[index].abs() / frequency < REST
        });
        if still {
            self.settle();
        }
    }

    fn integrate(&mut self, step: f64, stiffness: f64, damping: f64) {
        let error: [f64; WALL_POINTS] = std::array::from_fn(|index| self.position[index] - self.target[index]);
        for index in 0..WALL_POINTS {
            let before = (index + WALL_POINTS - 1) % WALL_POINTS;
            let after = (index + 1) % WALL_POINTS;
            let bend = error[before] + self.position[after] - self.target[after] - (error[index] + error[index]);
            self.velocity[index] += step * (stiffness * (bend - error[index]) - damping * self.velocity[index]);
        }
        for index in 0..WALL_POINTS {
            let position = self.position[index] + step * self.velocity[index];
            self.position[index] = position.clamp(ENTERING_DEPTH, LEAVING_DEPTH);
            if self.position[index] != position {
                self.velocity[index] = 0.0;
            }
        }
    }

    pub fn settle(&mut self) {
        self.position = self.target;
        self.velocity = FLAT;
        self.moving = false;
    }

    pub fn is_flat(&self) -> bool {
        self.position == FLAT
    }

    fn sample(&self, angle: f64) -> f64 {
        let turn = angle / TAU;
        let place = (turn - turn.floor()) * WALL_POINTS as f64;
        let index = place as usize % WALL_POINTS;
        let next = (index + 1) % WALL_POINTS;
        self.position[index] + (place - place.floor()) * (self.position[next] - self.position[index])
    }
}

pub fn contour_points(width: f64, height: f64) -> usize {
    if !(width > 0.0 && height > 0.0) || !(width + height).is_finite() {
        return 0;
    }
    LOBES * ((width + height) / POINT_SPACING).ceil().max(LEAST_POINTS_PER_LOBE) as usize
}

pub fn petal_edge(from_petal: f64) -> f64 {
    let (sine, cosine) = sine_and_cosine(remainder(from_petal, PI / 3.0));
    let offset = sine * LOBE_DISTANCE;
    cosine * LOBE_DISTANCE + (LOBE_RADIUS_SQUARED - offset * offset).sqrt()
}

pub fn petal_radius(wall: &Wall, half_width: f64, half_height: f64, rotation: f64, angle: f64) -> f64 {
    petal_edge(angle - LOBE_PHASE - rotation) + (DENT_SCALE / half_width.max(half_height)).min(1.0) * wall.sample(angle)
}

pub fn contour_angle(rotation: f64, index: usize, count: usize) -> f64 {
    rotation + LOBE_PHASE + PI / 6.0 + index as f64 * TAU / count as f64
}

pub fn placed(half_width: f64, half_height: f64, angle: f64, radius: f64) -> (f64, f64) {
    let (sine, cosine) = sine_and_cosine(angle);
    (half_width * (1.0 + radius * cosine), half_height * (1.0 + radius * sine))
}

pub fn contour_point(wall: &Wall, width: f64, height: f64, rotation: f64, index: usize) -> (f64, f64) {
    let (half_width, half_height) = (width / 2.0, height / 2.0);
    let angle = contour_angle(rotation, index, contour_points(width, height));
    placed(half_width, half_height, angle, petal_radius(wall, half_width, half_height, rotation, angle))
}
