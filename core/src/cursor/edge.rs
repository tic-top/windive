use super::segment::{APPROACH_SECONDS, Curve, Segment, TRACKING_DECAYS};
use super::{Vector, smooth};

const STEPS: usize = 256;
const DOCK_RADIUS: f64 = 23.0;
const DOCK_BLEND: f64 = 34.0;
const EDGE_SECONDS: f64 = f64::from_bits(0x3fc0909090909091);
const INNER_RADIUS: f64 = 18.0;
const LEAVING_PACE: f64 = f64::from_bits(0x3f723456789abcdf);
const ARRIVING_PACE: f64 = f64::from_bits(0x3f823456789abcdf);
const ARRIVING_RADIUS: f64 = 38.0;

#[derive(Clone, Debug, PartialEq)]
pub struct Edge {
    pub recovers_within: Option<f64>,
    step: f64,
    elapsed: [f64; STEPS + 1],
}

fn covered(distance: f64) -> f64 {
    smooth((distance - DOCK_RADIUS) / DOCK_BLEND + 0.5)
}

fn deepened(from: f64, to: f64) -> f64 {
    match (to < INNER_RADIUS, from < INNER_RADIUS) {
        (true, true) => to - from,
        (true, false) => to - INNER_RADIUS,
        (false, true) => INNER_RADIUS - from,
        (false, false) => 0.0,
    }
}

impl Edge {
    pub fn between(segment: &Segment, dock: Vector) -> Option<Self> {
        let duration = match segment.curve {
            Curve::Slow { duration } | Curve::Flight { duration } => duration,
            Curve::Tracking { omega, .. } => TRACKING_DECAYS / omega,
            Curve::Approach => APPROACH_SECONDS,
            Curve::Stationary => return None,
        };
        let step = duration * (1.0 / STEPS as f64);
        let (arriving, leaving) = (segment.target == dock, segment.origin == dock);
        let pace = if arriving { ARRIVING_PACE } else { LEAVING_PACE };
        let mut elapsed = [0.0; STEPS + 1];
        let mut distance = (segment.position(segment.start) - dock).length();
        let mut cover = covered(distance);
        let (mut crossing, mut held) = (0.0, 0.0);
        for index in 1..=STEPS {
            let time = step * index as f64;
            let reached = (segment.position(segment.start + time) - dock).length();
            let next = covered(reached);
            crossing += (next - cover).abs() * EDGE_SECONDS;
            elapsed[index] = held + (time + crossing);
            if arriving || leaving {
                let moved = deepened(distance, reached);
                let least = pace * if arriving { -moved } else { moved } + elapsed[index - 1];
                let kept = if elapsed[index] <= least { least } else { elapsed[index] };
                held += kept - elapsed[index];
                elapsed[index] = kept;
            }
            (distance, cover) = (reached, next);
        }
        if !(arriving || crossing > 0.0) {
            return None;
        }
        if let Curve::Slow { duration } = segment.curve {
            let shrink = duration / elapsed[STEPS];
            elapsed[1..STEPS].iter_mut().for_each(|time| *time *= shrink);
            elapsed[STEPS] = duration;
        }
        Some(Self { recovers_within: arriving.then_some(ARRIVING_RADIUS), step, elapsed })
    }

    pub fn lasts(&self) -> f64 {
        self.elapsed[STEPS]
    }

    pub fn curve_time(&self, elapsed: f64) -> f64 {
        if elapsed.is_nan() || elapsed <= 0.0 {
            return 0.0;
        }
        if self.lasts() <= elapsed {
            return self.step * STEPS as f64 + (elapsed - self.lasts());
        }
        let (mut low, mut high) = (0, STEPS);
        while high - low > 1 {
            let middle = (low + high) / 2;
            if self.elapsed[middle] <= elapsed { low = middle } else { high = middle }
        }
        let share = (elapsed - self.elapsed[low]) / (self.elapsed[high] - self.elapsed[low]);
        self.step * (share + low as f64)
    }

    pub fn recovery(&self, distance: f64) -> f64 {
        self.recovers_within.map_or(0.0, |radius| smooth((radius - distance) / DOCK_BLEND))
    }
}
