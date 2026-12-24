use std::f64::consts::TAU;

use super::Vector;
use crate::visual::sine_and_cosine;

#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Spring {
    response: f64,
    damping: f64,
}

pub const GLIDE: Spring = Spring::new(0.35, 0.8);
pub const FOLLOW: Spring = Spring::new(0.14, 1.0);
pub const DOCK: Spring = Spring::new(0.065, 1.0);
pub const DRIFT: Spring = Spring::new(TAU, 1.0);

struct Moment {
    decay: f64,
    rate: f64,
    sine: f64,
    cosine: f64,
    left: f64,
    seconds: f64,
}

impl Moment {
    fn apply(&self, value: &mut f64, velocity: &mut f64, target: f64) {
        let gap = target - *value;
        let drive = gap * self.decay - *velocity;
        if self.rate > 0.0 {
            let still = self.left * (self.rate * self.sine + self.decay * self.cosine);
            let moving = self.left * (self.decay * self.sine - self.rate * self.cosine) / self.rate;
            *velocity = gap * still + drive * moving;
            *value += gap - (gap * self.cosine + drive * (self.sine / self.rate)) * self.left;
        } else {
            let moving = (self.decay * self.seconds + -1.0) * self.left;
            *velocity = gap * (self.decay * self.left) + drive * moving;
            *value += gap - (gap + drive * self.seconds) * self.left;
        }
    }
}

impl Spring {
    pub const fn new(response: f64, damping: f64) -> Self {
        Self { response, damping }
    }

    pub const fn bouncing(duration: f64, bounce: f64) -> Self {
        Self::new(duration, 1.0 - bounce)
    }

    fn rate(self) -> f64 {
        (1.0 - self.damping * self.damping).abs().sqrt() * TAU / self.response
    }

    fn decay(self) -> f64 {
        self.damping * TAU / self.response
    }

    pub fn pace(self) -> f64 {
        let (rate, decay) = (self.rate(), self.decay());
        TAU / (rate * rate + decay * decay).sqrt() / TAU
    }

    fn after(self, seconds: f64) -> Option<Moment> {
        let (rate, decay) = (self.rate(), self.decay());
        (seconds > 0.0).then(|| {
            let (sine, cosine) = sine_and_cosine(seconds * rate);
            Moment { decay, rate, sine, cosine, left: (-(decay * seconds)).exp(), seconds }
        })
    }

    pub fn update(self, value: &mut f64, velocity: &mut f64, target: f64, seconds: f64) {
        if let Some(moment) = self.after(seconds) {
            moment.apply(value, velocity, target);
        }
    }
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Track {
    pub position: Vector,
    pub velocity: Vector,
    pub target: Vector,
}

impl Track {
    pub fn at(place: Vector) -> Self {
        Self { position: place, velocity: Vector::ZERO, target: place }
    }

    pub fn update(&mut self, spring: Spring, seconds: f64) {
        if let Some(moment) = spring.after(seconds) {
            moment.apply(&mut self.position.x, &mut self.velocity.x, self.target.x);
            moment.apply(&mut self.position.y, &mut self.velocity.y, self.target.y);
        }
    }

    pub fn energy(&self, spring: Spring) -> f64 {
        let gap = self.position - self.target;
        let pace = spring.pace();
        let speed = self.velocity.x * self.velocity.x + self.velocity.y * self.velocity.y;
        (gap.x * gap.x + gap.y * gap.y + pace * (speed * pace)).sqrt()
    }
}
