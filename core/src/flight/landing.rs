use super::spring::{DRIFT, FOLLOW, GLIDE, Spring, Track};
use super::{Vector, eased};
use crate::swift_math;

const STEPS_PER_SECOND: f64 = 240.0;
const LONGEST_STEP: f64 = 2.0;
const TOP_RATE: f64 = 18.0;
const RATE_GROWTH: f64 = 18.0;
const LEAST_ROOM: f64 = 24.0;
const SIDEWAYS_SHARE: f64 = 0.4;
const HEADROOM_SHARE: f64 = 0.22;
const TYPICAL_SPEED: f64 = 600.0;
const RETURN_RATE: f64 = 14.44410415443583;
const REACH_TO_RATE: f64 = 1.4;
const TOP_FIRST_RATE: f64 = 4.0;
pub(crate) const LEAST_CLEARANCE: f64 = 0.25;
const SETTLED_ENERGY: f64 = 0.05;
const SETTLED_GLIDE: f64 = 0.0025000000000000005;
const PROGRESS_SPAN: f64 = 0.55;

#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Landing {
    pub decay: Vector,
    pub rate: f64,
    pub glide: Vector,
    pub pull: Track,
}

fn reach(room: f64, speed: f64, longest: f64) -> f64 {
    let seconds = if speed >= 1.0 { room / speed } else { room };
    if seconds < longest { seconds } else { longest }
}

impl Landing {
    pub fn new(start: Vector, velocity: Vector, target: Option<Vector>, clearance: f64) -> Self {
        let end = target.unwrap_or(Vector::ZERO);
        let across = (end.x - start.x).abs();
        let along = (end.y - start.y).abs();
        let travel = swift_math::max(swift_math::max(across * SIDEWAYS_SHARE, along), LEAST_ROOM);
        let speed = TYPICAL_SPEED.hypot(swift_math::max(velocity.x.abs(), velocity.y.abs()));
        let mut longest = travel / speed;
        let rate = if target.is_none() {
            let natural = GLIDE.pace();
            longest = if natural < longest { natural } else { longest };
            RETURN_RATE
        } else {
            (1.0 / (longest * REACH_TO_RATE)).min(TOP_FIRST_RATE)
        };

        let toward = velocity.x * (end.x - start.x) > 0.0;
        let (mut room_across, room_along) = if end == Vector::ZERO {
            (if toward && travel <= across { across } else { travel }, along)
        } else {
            let share = (if across < travel { across } else { travel }) * HEADROOM_SHARE;
            let least = if share >= LEAST_ROOM { share } else { LEAST_ROOM };
            (
                if toward && least <= across { across } else { least },
                if velocity.y < 0.0 { least } else { (end.y - start.y).max(1.0) },
            )
        };
        let allowed = if clearance >= LEAST_CLEARANCE { clearance } else { LEAST_CLEARANCE };
        room_across = if allowed < room_across { allowed } else { room_across };

        let across_seconds = reach(room_across, velocity.x.abs(), longest);
        let along_seconds = reach(room_along, velocity.y.abs(), longest);
        let glide = Vector { x: velocity.x * across_seconds, y: velocity.y * along_seconds };
        Self {
            decay: Vector {
                x: 1.0 / (rate * across_seconds),
                y: if along_seconds > 0.0 { 1.0 / (rate * along_seconds) } else { 0.0 },
            },
            rate,
            glide,
            pull: Track { position: start + glide, velocity: Vector::ZERO, target: end },
        }
    }

    pub fn is_settled(&self) -> bool {
        self.pull.energy(DRIFT) < SETTLED_ENERGY
            && self.glide.x * self.glide.x + self.glide.y * self.glide.y < SETTLED_GLIDE
    }

    pub fn goal(&self) -> Vector {
        self.pull.position - self.glide
    }

    fn drift(&mut self, seconds: f64) {
        self.glide.x *= (seconds * -self.decay.x).exp();
        self.glide.y *= (seconds * -self.decay.y).exp();
        self.pull.update(DRIFT, seconds);
    }

    pub fn advance(&mut self, seconds: f64, mut follow: impl FnMut(Vector, f64)) {
        let seconds = if seconds > LONGEST_STEP { LONGEST_STEP } else { seconds };
        let count = (seconds * STEPS_PER_SECOND).ceil().max(1.0);
        let step = seconds / count;
        let half = step * 0.5;
        let growth = half * RATE_GROWTH;
        for _ in 0..count as u64 {
            let middle = (growth + self.rate).min(TOP_RATE);
            self.drift(half * (self.rate + middle) * 0.5);
            follow(self.goal(), step);
            let last = (growth + middle).min(TOP_RATE);
            self.rate = last;
            self.drift(half * (middle + last) * 0.5);
        }
    }
}

#[derive(Clone, Copy, Debug, PartialEq)]
pub struct DockPull {
    pub start: Vector,
    pub fold: f64,
    pub landing: Landing,
    pub artwork: Track,
}

impl DockPull {
    pub fn advance(&mut self, seconds: f64) {
        let artwork = &mut self.artwork;
        self.landing.advance(seconds, |goal, step| {
            artwork.target = goal;
            artwork.update(FOLLOW, step);
        });
        self.artwork.target = self.landing.goal();
    }

    pub fn progress(&self) -> f64 {
        let path = self.landing.pull.target - self.start;
        let moved = self.artwork.position - self.start;
        let length = (path.x * path.x + path.y * path.y).max(1.0);
        eased((path.x * moved.x + path.y * moved.y) / length / PROGRESS_SPAN)
    }

    pub fn is_settled(&self) -> bool {
        self.landing.is_settled() && self.artwork.energy(FOLLOW) < SETTLED_ENERGY
    }
}

pub fn spring_for_headroom(clearance: f64, speed: f64) -> Spring {
    Spring::new(clearance * -std::f64::consts::TAU / speed, 1.0)
}
