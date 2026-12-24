use super::motion::Point;

const STEP: f64 = 0.6;
const LONGEST_FRAME: f64 = 0.05;
pub const RESTING_PRESSURE: f64 = 0.35;
const GOLDEN: u64 = 0x9e37_79b9_7f4a_7c15;
const WOBBLE: u64 = 0x5899_65cc_7537_4cc3;
const DENSITY: u64 = 0xd1b5_4a32_d192_ed03;
const LIFT_LENGTH: u64 = 0xa076_1d64_78bd_642f;
const LIFT_STRENGTH: u64 = 0xe703_7ed1_a0b4_28db;
const LIFT_CURVE: u64 = 0x8ebc_6af0_9c88_c6e3;

#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Nib {
    pub width: f64,
    pub concentration: f64,
    pub height: f64,
    pub seed: u64,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Pen {
    pub x: f64,
    pub y: f64,
    pub speed: f64,
    pub pressure: f64,
    pub remaining: f64,
    pub distance: f64,
    lift_length: f64,
    lift_strength: f64,
    lift_curve: f64,
}

#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Stamp {
    pub x: f64,
    pub y: f64,
    pub radius: f64,
    pub keep: f64,
}

impl Stamp {
    pub fn reach(&self) -> f64 {
        self.radius + 0.5
    }

    pub fn cover(&self, row: &mut [u8], left: f64, dy: f64) {
        let keep = (self.keep * 65536.0).round() as u32;
        let ink = |alpha: u8| 255 - (((255 - u32::from(alpha)) * keep + 32768) >> 16);
        let half = |radius: f64| (radius * radius - dy * dy).max(0.0).sqrt();
        let limit = row.len() as f64;
        let (outer, inner) = (half(self.reach()), half((self.reach() - 1.0).max(0.0)));
        let from = (-left - outer).floor().clamp(0.0, limit) as usize;
        let until = (outer - left).ceil().clamp(0.0, limit) as usize;
        let full = (-left - inner).ceil().clamp(from as f64, until as f64) as usize;
        let edge = (inner - left).floor().clamp(full as f64, until as f64) as usize;
        for index in (from..full).chain(edge..until) {
            let dx = left + index as f64;
            let coverage = (self.reach() - (dx * dx + dy * dy).sqrt()).clamp(0.0, 1.0);
            let alpha = row[index];
            row[index] = ink(alpha).min((coverage * 255.0).round() as u32).max(u32::from(alpha)) as u8;
        }
        for alpha in &mut row[full..edge] {
            *alpha = ink(*alpha) as u8;
        }
    }
}

impl Nib {
    fn noise(&self, salt: u64, distance: f64) -> f64 {
        let place = distance / (self.width * 4.0).max(12.0);
        let cell = place.floor();
        let part = place - cell;
        let blend = (part * part) * (3.0 - (part + part));
        let start = (cell as u64).wrapping_mul(GOLDEN).wrapping_add(salt).wrapping_add(self.seed);
        let value = |mut bits: u64| {
            bits = (bits ^ (bits >> 30)).wrapping_mul(0xbf58_476d_1ce4_e5b9);
            bits = (bits ^ (bits >> 27)).wrapping_mul(0x94d0_49bb_1331_11eb);
            let unit = ((bits >> 42) ^ (bits >> 11)) as f64 / 9_007_199_254_740_991.0;
            (unit + unit) + -1.0
        };
        (1.0 - blend) * value(start) + blend * value(start.wrapping_add(GOLDEN))
    }

    fn stamp(&self, at: Point, distance: f64, radius: f64, ink: f64) -> Option<Stamp> {
        if self.concentration <= 0.0 {
            return None;
        }
        let swell = (self.noise(0, distance) * 0.12 + 1.0) + self.noise(WOBBLE, distance * 3.7) * 0.025;
        let density = self.noise(DENSITY, distance) * 0.1 + 1.0;
        let keep = (self.concentration * (density * -ink)).exp();
        Some(Stamp { x: at.0, y: at.1, radius: (radius * 1.4) * swell, keep })
    }
}

pub fn ease(speed: f64, pressure: f64, heights: f64, seconds: f64) -> (f64, f64) {
    let seconds = seconds.min(LONGEST_FRAME);
    let speed = speed + (1.0 - (seconds * -10.0).exp()) * (heights / seconds - speed);
    let target = (speed * -0.95 + 1.18).clamp(0.12, 1.0);
    (speed, pressure + (1.0 - (seconds * -6.0).exp()) * (target - pressure))
}

impl Pen {
    pub fn new(at: Point) -> Pen {
        Pen { x: at.0, y: at.1, pressure: RESTING_PRESSURE, ..Pen::default() }
    }

    fn radius(&self, nib: &Nib) -> f64 {
        let slowed = (self.speed * -0.3 + 1.12).clamp(0.55, 1.12);
        (nib.width * 0.25 * (self.pressure * 0.0042 + 0.0016)) / 0.0058 * slowed / 1.12
    }

    fn ink(&self) -> f64 {
        (self.pressure * 1.05 + 0.55) * 1.9 * (self.speed * -0.45 + 1.25).clamp(0.6, 1.25)
    }

    pub fn resume(&mut self, nib: &Nib) {
        self.remaining = self.radius(nib) * STEP;
    }

    pub fn begin(&mut self, nib: &Nib, put: &mut impl FnMut(Stamp)) {
        self.resume(nib);
        nib.stamp((self.x, self.y), 0.0, self.radius(nib), self.ink()).into_iter().for_each(put);
    }

    pub fn advance(
        &mut self,
        nib: &Nib,
        route: impl Iterator<Item = Point>,
        length: f64,
        left: Option<f64>,
        seconds: f64,
        put: &mut impl FnMut(Stamp),
    ) {
        if seconds <= 0.0 {
            route.for_each(|point| (self.x, self.y) = point);
            return;
        }
        let seconds = seconds.min(LONGEST_FRAME);
        (self.speed, self.pressure) = ease(self.speed, self.pressure, length / nib.height.max(1.0), seconds);
        let (radius, ink) = (self.radius(nib), self.ink());
        if length < 1e-4 {
            let pooled = (seconds * ink) * 4.0;
            nib.stamp((self.x, self.y), self.distance, radius * 1.15, pooled).into_iter().for_each(put);
            return;
        }
        if self.lift_curve == 0.0
            && let Some(left) = left
        {
            self.lift(nib, left.max(0.0), length);
        }
        let step = (radius * STEP).max(0.15);
        let mut done = 0.0;
        for point in route {
            let (dx, dy) = (point.0 - self.x, point.1 - self.y);
            let reach = dx.hypot(dy);
            if reach <= 0.0 {
                continue;
            }
            let mut at = self.remaining;
            while at <= reach {
                let weight = left.map_or(1.0, |left| self.weight((length + left - done - at).max(0.0)));
                let place = (self.x + dx * at / reach, self.y + dy * at / reach);
                nib.stamp(place, at + self.distance, radius * weight, ink * weight).into_iter().for_each(&mut *put);
                at += step;
            }
            self.remaining = at - reach;
            self.distance += reach;
            done += reach;
            (self.x, self.y) = point;
        }
    }

    fn lift(&mut self, nib: &Nib, left: f64, length: f64) {
        let unit = |salt: u64| (nib.noise(salt, 0.0) + 1.0) * 0.5;
        let total = left + length;
        let widest = nib.width * (unit(LIFT_LENGTH) * 1.45 + 0.35);
        let reach = ((total + self.distance) * 0.18).min(widest) * 0.5;
        if reach <= 0.0 || total > length + reach {
            return;
        }
        let hurry = ((self.speed - 0.04) * 2.0).clamp(0.0, 1.0) * 0.9;
        self.lift_strength = hurry * ((unit(LIFT_STRENGTH) - 0.2) / 0.8).max(0.0).powf(0.65);
        self.lift_length = total.min(reach);
        self.lift_curve = nib.noise(LIFT_CURVE, 0.0) * 0.65 + 1.3;
    }

    fn weight(&self, left: f64) -> f64 {
        if self.lift_curve == 0.0 {
            return 1.0;
        }
        let part = (left / self.lift_length).min(1.0).powf(self.lift_curve);
        1.0 - self.lift_strength * (1.0 - (part * part) * (3.0 - (part + part)))
    }
}
