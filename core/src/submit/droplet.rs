use std::f64::consts::{FRAC_PI_2, TAU};

use crate::motion::ease_smoothstep;
use crate::visual::arrow::sprung;
use crate::visual::blossom::LOBE_PHASE;
use crate::visual::onboarding::settle;

const START: f64 = 0.096 * 1.25;
const FALL: f64 = 0.2625;
const FALL_SPEED: f64 = 2.4;
const FALL_DISTANCE: f64 = 30.0;
const SHAPE: f64 = 0.2125;
const SHAPE_SPEED: f64 = 1.6;
const SMALL: f64 = 24.0;
const GROWTH: f64 = 4.0;
const PETALS_START: f64 = 0.3;
const PETALS_SPAN: f64 = 0.58;
const TURN_START: f64 = FALL - 0.0875;
const TURN_PERIOD: f64 = 6.0;
const NECK_REACH: f64 = 2.4;

struct Swing {
    start: f64,
    rise: f64,
    height: f64,
    spring: f64,
    bounce: f64,
}

const SPRING_DURATION: f64 = 0.65;
const OVERSHOOT: Swing = Swing { start: 0.1125, rise: 0.09375, height: 3.0, spring: 0.325, bounce: 0.0 };
const LIFT: Swing = Swing { start: 0.175, rise: 0.1125, height: 6.5, spring: 0.3625, bounce: 0.59 };

pub const END: f64 = START + LIFT.end();

impl Swing {
    const fn end(&self) -> f64 {
        self.start + self.rise + SPRING_DURATION
    }

    fn at(&self, time: f64) -> f64 {
        if time <= self.start || time >= self.end() {
            return 0.0;
        }
        let rising = time - self.start;
        if rising < self.rise {
            return self.height * ease_smoothstep(rising / self.rise);
        }
        let falling = rising - self.rise;
        let settled = if self.bounce == 0.0 {
            settle(self.spring, falling)
        } else {
            sprung(self.spring, 1.0 - self.bounce, falling)
        };
        self.height * (1.0 - settled)
    }
}

#[repr(C)]
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Droplet {
    pub top: f64,
    pub radius: f64,
    pub petals: f64,
    pub turn: f64,
    pub lift: f64,
    pub gap: f64,
    pub visible: bool,
    pub attached: bool,
    pub settled: bool,
}

fn approach(time: f64, duration: f64, speed: f64) -> f64 {
    let x = (time / duration).min(1.0);
    let rest = 1.0 - x;
    ease_smoothstep(x) + speed * duration * x * rest * rest
}

pub fn droplet(elapsed: f64) -> Droplet {
    let resting = elapsed.is_nan();
    let time = if resting { f64::INFINITY } else { elapsed - START };
    if time < 0.0 {
        return Droplet {
            top: 0.0,
            radius: 0.0,
            petals: 0.0,
            turn: 0.0,
            lift: 0.0,
            gap: 0.0,
            visible: false,
            attached: false,
            settled: false,
        };
    }
    let fall = approach(time, FALL, FALL_SPEED);
    let radius = (SMALL + GROWTH * approach(time, SHAPE, SHAPE_SPEED)) / 2.0;
    let lift = LIFT.at(time);
    let below = FALL_DISTANCE * fall - SMALL;
    let gap = below + lift;
    let turning = if resting { 0.0 } else { (time - TURN_START).max(0.0) };
    Droplet {
        top: below + OVERSHOOT.at(time),
        radius,
        petals: ease_smoothstep(((fall - PETALS_START) / PETALS_SPAN).clamp(0.0, 1.0)),
        turn: FRAC_PI_2 - LOBE_PHASE + turning / TURN_PERIOD * TAU,
        lift,
        gap,
        visible: below > -2.0 * radius,
        attached: time < FALL && gap > -2.0 * radius && gap < NECK_REACH,
        settled: resting || elapsed >= END,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn it_falls_out_of_the_header_and_lands_below_it() {
        assert!(!droplet(0.0).visible && !droplet(0.119).visible);
        let leaving = droplet(0.2);
        assert!(leaving.visible && leaving.attached && leaving.top < 0.0);
        let landed = droplet(0.12 + FALL);
        assert!(landed.visible && !landed.attached && landed.radius == 14.0 && landed.petals == 1.0);
        let rest = droplet(1.2);
        assert_eq!((rest.top, rest.lift, rest.settled), (6.0, 0.0, true));
        assert!(!droplet(1.05).settled && droplet(END).settled);
        assert!(OVERSHOOT.end() < LIFT.end());
    }

    #[test]
    fn it_keeps_turning_once_a_revolution_every_six_seconds() {
        assert!((droplet(8.0).turn - droplet(2.0).turn - TAU).abs() < 1e-12);
    }

    #[test]
    fn it_rests_upright_when_nothing_may_move() {
        let rest = droplet(f64::NAN);
        assert_eq!((rest.top, rest.radius, rest.petals, rest.settled), (6.0, 14.0, 1.0, true));
        assert_eq!(rest.turn, FRAC_PI_2 - LOBE_PHASE);
    }

    #[test]
    fn it_moves_without_a_jump() {
        let mut previous = droplet(0.1201);
        for step in 1..12_000 {
            let next = droplet(0.1201 + f64::from(step) * 1e-4);
            for (before, after) in [(previous.top, next.top), (previous.lift, next.lift), (previous.radius, next.radius)] {
                assert!((after - before).abs() < 0.07, "{before} to {after} at step {step}");
            }
            previous = next;
        }
    }
}
