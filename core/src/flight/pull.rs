use super::Vector;
use super::landing::Landing;
use super::spring::{FOLLOW, Track};

const SETTLED: f64 = 0.1;

#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Pull {
    pub offset: Track,
    pub growth: Track,
    pub landing: Option<Landing>,
    pub growth_per_point: Vector,
    pub time: f64,
}

impl Pull {
    pub fn at(offset: Vector, time: f64) -> Self {
        Self { offset: Track::at(offset), time, ..Self::default() }
    }

    fn aim(&mut self, goal: Vector) {
        self.offset.target = goal;
        self.growth.target = self.growth_per_point.scaled(goal.y.min(0.0));
    }

    pub fn advance(&mut self, now: f64) {
        if self.time >= now {
            return;
        }
        let seconds = now - self.time;
        self.time = now;
        let Some(mut landing) = self.landing else {
            self.offset.update(FOLLOW, seconds);
            self.growth.update(FOLLOW, seconds);
            return;
        };
        landing.advance(seconds, |goal, step| {
            self.aim(goal);
            self.offset.update(FOLLOW, step);
            self.growth.update(FOLLOW, step);
        });
        self.aim(landing.goal());
        self.landing = Some(landing);
    }

    pub fn let_go(&mut self, now: f64, velocity: Option<Vector>) {
        self.time = if self.time <= now { now } else { self.time };
        let (from, velocity) = match velocity {
            Some(velocity) => (self.offset.target, velocity),
            None => (self.offset.position, self.offset.velocity),
        };
        self.landing = Some(Landing::new(from, velocity, None, f64::INFINITY));
        self.aim(from);
    }

    pub fn is_settled(&self) -> bool {
        self.landing.is_none_or(|landing| landing.is_settled())
            && self.offset.energy(FOLLOW) < SETTLED
            && self.growth.energy(FOLLOW) < SETTLED
    }
}
