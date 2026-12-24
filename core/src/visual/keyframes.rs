use super::arrow::sprung;
use super::mix;
use crate::motion::ease_smoothstep;

#[derive(Clone, Copy, Debug)]
pub enum Curve {
    Straight,
    EaseIn,
    EaseOut,
    EaseInOut,
}

#[derive(Clone, Copy, Debug)]
pub enum Move {
    Cubic { leaving: Option<f64>, arriving: Option<f64> },
    Line(Curve),
    Spring { response: f64, bounce: f64 },
}

#[derive(Clone, Copy, Debug)]
pub struct Key {
    pub to: f64,
    pub over: f64,
    pub by: Move,
}

pub const fn cubic(to: f64, over: f64) -> Key {
    Key { to, over, by: Move::Cubic { leaving: None, arriving: None } }
}

pub const fn arriving(to: f64, over: f64, speed: f64) -> Key {
    Key { to, over, by: Move::Cubic { leaving: None, arriving: Some(speed) } }
}

pub const fn leaving(to: f64, over: f64, speed: f64) -> Key {
    Key { to, over, by: Move::Cubic { leaving: Some(speed), arriving: None } }
}

pub const fn line(to: f64, over: f64, curve: Curve) -> Key {
    Key { to, over, by: Move::Line(curve) }
}

pub const fn spring(to: f64, over: f64, response: f64, bounce: f64) -> Key {
    Key { to, over, by: Move::Spring { response, bounce } }
}

pub struct Track<'a> {
    pub from: f64,
    pub keys: &'a [Key],
}

impl Curve {
    pub fn at(self, progress: f64) -> f64 {
        match self {
            Curve::Straight => progress,
            Curve::EaseIn => bezier(0.42, 1.0, progress),
            Curve::EaseOut => bezier(0.0, 0.58, progress),
            Curve::EaseInOut => bezier(0.42, 0.58, progress),
        }
    }
}

fn bezier(first: f64, second: f64, progress: f64) -> f64 {
    if progress.is_nan() || progress >= 1.0 {
        return 1.0;
    }
    if progress <= 0.0 {
        return 0.0;
    }
    let across = |t: f64| {
        let rest = 1.0 - t;
        3.0 * rest * rest * t * first + 3.0 * rest * t * t * second + t * t * t
    };
    let (mut low, mut high) = (0.0, 1.0);
    for _ in 0..52 {
        let middle = (low + high) / 2.0;
        if across(middle) < progress {
            low = middle;
        } else {
            high = middle;
        }
    }
    ease_smoothstep((low + high) / 2.0)
}

impl Track<'_> {
    fn joint(&self, index: usize) -> f64 {
        let Some(key) = index.checked_sub(1).map(|index| self.keys[index]) else { return 0.0 };
        let Some(next) = self.keys.get(index) else { return 0.0 };
        let before = index.checked_sub(2).map_or(self.from, |index| self.keys[index].to);
        (next.to - before) / (key.over + next.over)
    }

    fn arrival(&self, index: usize) -> Option<f64> {
        match index.checked_sub(1).filter(|before| *before > 0).map(|before| self.keys[before].by) {
            Some(Move::Cubic { arriving, .. }) => arriving,
            _ => None,
        }
    }

    fn departure(&self, index: usize) -> Option<f64> {
        match self.keys.get(index).map(|key| key.by) {
            Some(Move::Cubic { leaving, .. }) => leaving,
            _ => None,
        }
    }

    pub fn at(&self, seconds: f64) -> f64 {
        let (mut from, mut start) = (self.from, 0.0);
        for (index, key) in self.keys.iter().enumerate() {
            let time = seconds - start;
            if time < key.over {
                return self.within(index, from, time.max(0.0));
            }
            from = match key.by {
                Move::Spring { .. } if index + 1 == self.keys.len() => self.within(index, from, key.over),
                _ => key.to,
            };
            start += key.over;
        }
        from
    }

    fn within(&self, index: usize, from: f64, time: f64) -> f64 {
        let Key { to, over, by } = self.keys[index];
        let x = time / over;
        match by {
            Move::Line(curve) => mix(from, to, curve.at(x)),
            Move::Spring { response, bounce } => mix(from, to, sprung(response, 1.0 - bounce, time)),
            Move::Cubic { leaving, arriving } => {
                let begin = leaving.or_else(|| self.arrival(index)).unwrap_or_else(|| self.joint(index));
                let end = arriving.or_else(|| self.departure(index + 1)).unwrap_or_else(|| self.joint(index + 1));
                let rest = 1.0 - x;
                mix(from, to, ease_smoothstep(x)) + x * rest * over * (rest * begin - x * end)
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_track_starts_ends_and_passes_through_every_key() {
        let track = Track { from: 4.0, keys: &[cubic(0.0, 0.5), arriving(-5.5, 0.25, 0.0), line(2.0, 1.0, Curve::EaseInOut)] };
        assert_eq!([-1.0, 0.0, 0.5, 0.75, 1.75, 9.0].map(|time| track.at(time)), [4.0, 4.0, 0.0, -5.5, 2.0, 2.0]);
        assert!((track.at(1.25) + 1.75).abs() < 1e-12);
    }

    #[test]
    fn only_the_first_arriving_speed_is_forgotten() {
        let track = Track { from: 0.0, keys: &[arriving(1.0, 1.0, 3.0), arriving(3.0, 1.0, 7.0), cubic(4.0, 1.0)] };
        let step = 1e-7;
        let speed = |time: f64| (track.at(time + step) - track.at(time)) / step;
        assert!((speed(1.0) - 1.5).abs() < 1e-4 && (speed(2.0) - 7.0).abs() < 1e-4, "{} {}", speed(1.0), speed(2.0));
    }

    #[test]
    fn a_joint_without_a_speed_keeps_the_speed_continuous() {
        let track = Track { from: 0.0, keys: &[cubic(1.0, 0.5), cubic(4.0, 1.0)] };
        let step = 1e-6;
        let speed = |time: f64| (track.at(time + step) - track.at(time - step)) / (2.0 * step);
        assert!((speed(0.5 - 2.0 * step) - 4.0 / 1.5).abs() < 1e-3);
        assert!((speed(0.5 + 2.0 * step) - 4.0 / 1.5).abs() < 1e-3);
    }
}
