use super::edge::Edge;
use super::{Vector, smooth, unit};
use crate::motion::ease_exponential;

pub const APPROACH_SECONDS: f64 = 0.16;
pub const TRACKING_DECAYS: f64 = 16.0;
pub const SEGMENT_LIMIT: usize = 256;

#[derive(Clone, Copy, Debug, PartialEq)]
pub enum Curve {
    Slow { duration: f64 },
    Flight { duration: f64 },
    Tracking { omega: f64, velocity: Vector, rounds: bool },
    Stationary,
    Approach,
}

#[derive(Clone, Debug, PartialEq)]
pub struct Segment {
    pub start: f64,
    pub target: Vector,
    pub origin: Vector,
    pub curve: Curve,
    pub fades: bool,
    pub edge: Option<Edge>,
}

impl Segment {
    pub fn new(start: f64, target: Vector, origin: Vector, curve: Curve) -> Self {
        Self { start, target, origin, curve, fades: true, edge: None }
    }

    pub fn stationary(start: f64, point: Vector) -> Self {
        Self::new(start, point, point, Curve::Stationary)
    }

    pub fn elapsed(&self, time: f64) -> f64 {
        let elapsed = time - self.start;
        match &self.edge {
            Some(edge) => edge.curve_time(elapsed),
            None if elapsed >= 0.0 => elapsed,
            None => 0.0,
        }
    }

    pub fn end(&self) -> f64 {
        let duration = match self.curve {
            Curve::Slow { duration } => duration,
            Curve::Flight { .. } => self.flight_duration(),
            Curve::Tracking { .. } | Curve::Stationary | Curve::Approach => 0.0,
        };
        duration + self.start
    }

    pub fn flight_duration(&self) -> f64 {
        match self.curve {
            Curve::Flight { duration } => self.edge.as_ref().map_or(duration, |edge| edge.lasts()),
            _ => 0.0,
        }
    }

    pub fn cross(&mut self, dock: Vector) {
        self.fades = false;
        self.edge = Edge::between(self, dock);
    }

    pub fn position(&self, time: f64) -> Vector {
        let elapsed = self.elapsed(time);
        let toward = |progress: f64| self.origin + (self.target - self.origin).scaled(progress);
        match self.curve {
            Curve::Slow { duration } => toward(ease_exponential(unit(elapsed / duration))),
            Curve::Flight { duration } => toward(smooth(elapsed / duration)),
            Curve::Approach => toward(ease_exponential(unit(elapsed / APPROACH_SECONDS))),
            Curve::Stationary => self.target,
            Curve::Tracking { omega, velocity, .. } => {
                if elapsed * omega >= TRACKING_DECAYS {
                    return self.target;
                }
                let offset = self.origin - self.target;
                let moved = offset + (velocity + offset.scaled(omega)).scaled(elapsed);
                self.target + moved.scaled((-(omega * elapsed)).exp())
            }
        }
    }
}

pub fn active(segments: &[Segment], time: f64) -> &Segment {
    let started = segments.partition_point(|segment| segment.start <= time);
    &segments[started.max(1) - 1]
}

pub fn append(segments: &mut Vec<Segment>, segment: Segment) {
    if segments.len() >= SEGMENT_LIMIT {
        segments.drain(..segments.len() - (SEGMENT_LIMIT - 1));
    }
    segments.push(segment);
}
