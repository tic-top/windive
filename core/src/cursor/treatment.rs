use super::{List, Vector, smooth, unit};

pub const TREATMENTS: [&str; 5] = ["system", "black", "cua", "clickEffects", "skydive"];
pub const DEFAULT_TREATMENT: &str = "skydive";
pub const MARK_LIMIT: usize = 128;

pub const DART: [Vector; 4] =
    [Vector { x: 0.0, y: 0.0 }, Vector { x: 4.0, y: 18.0 }, Vector { x: 8.5, y: 10.5 }, Vector { x: 17.5, y: 9.0 }];

const TRAIL_WIDTH: f64 = 4.0;
const TRAIL_OPACITY: f64 = 0.75;
const TRAIL_LIFE: f64 = 0.4;
const RING_START: f64 = 2.0;
const RING_RADIUS: f64 = 37.5;
const RING_LINE: f64 = 3.0;
const RING_LIFE: f64 = 0.8;
const EASE_X: f64 = 0.42;
const EASE_STEPS: usize = 48;

pub fn index(name: &str) -> usize {
    let position = |name| TREATMENTS.iter().position(|item| *item == name);
    position(name).or_else(|| position(DEFAULT_TREATMENT)).unwrap_or(0)
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Mark {
    pub from_x: f64,
    pub from_y: f64,
    pub to_x: f64,
    pub to_y: f64,
    pub width: f64,
    pub radius: f64,
    pub opacity: f64,
    pub tint: f64,
}

#[derive(Clone, Copy, Debug, Default, PartialEq)]
struct Trace {
    from: Vector,
    to: Vector,
    born: f64,
    ring: bool,
    reduced: bool,
}

impl Trace {
    fn life(&self) -> f64 {
        if self.ring { RING_LIFE } else { TRAIL_LIFE }
    }

    fn mark(&self, now: f64, scale: f64) -> Mark {
        let age = unit((now - self.born) / self.life());
        let placed = Mark { from_x: self.from.x, from_y: self.from.y, to_x: self.to.x, to_y: self.to.y, ..Mark::default() };
        if self.ring {
            let grown = if self.reduced { 1.0 } else { 1.0 - (1.0 - age).powi(3) };
            Mark {
                width: RING_LINE / scale,
                radius: (RING_START + (RING_RADIUS - RING_START) * grown) / scale,
                opacity: 1.0 - age,
                tint: age,
                ..placed
            }
        } else {
            Mark { width: TRAIL_WIDTH, opacity: TRAIL_OPACITY * (1.0 - age), tint: ease_in_out(age), ..placed }
        }
    }
}

pub struct Effects {
    at: Vector,
    traces: List<Trace, MARK_LIMIT>,
}

impl Effects {
    pub fn new(at: Vector) -> Self {
        Self { at, traces: List::default() }
    }

    pub fn event(&mut self, pressed: bool, to: Vector, now: f64, reduced: bool) -> bool {
        let from = std::mem::replace(&mut self.at, to);
        self.settle(now);
        if from != to {
            let from = if reduced { to } else { from };
            self.add(Trace { from, to, born: now, ring: false, reduced });
        }
        if pressed {
            self.add(Trace { from: to, to, born: now, ring: true, reduced });
        }
        !self.traces.is_empty()
    }

    pub fn marks(&mut self, now: f64, scale: f64) -> List<Mark, MARK_LIMIT> {
        self.settle(now);
        self.traces.iter().map(|trace| trace.mark(now, scale)).collect()
    }

    fn add(&mut self, trace: Trace) {
        if !self.traces.push(trace) {
            self.traces = self.traces.iter().copied().skip(1).collect();
            self.traces.push(trace);
        }
    }

    fn settle(&mut self, now: f64) {
        self.traces = self.traces.iter().copied().filter(|trace| now - trace.born < trace.life()).collect();
    }
}

fn ease_in_out(time: f64) -> f64 {
    let (mut low, mut high) = (0.0, 1.0);
    for _ in 0..EASE_STEPS {
        let middle: f64 = (low + high) / 2.0;
        let rest = 1.0 - middle;
        let x = 3.0 * rest * middle * (rest * EASE_X + middle * (1.0 - EASE_X)) + middle.powi(3);
        if x < time { low = middle } else { high = middle }
    }
    smooth((low + high) / 2.0)
}
