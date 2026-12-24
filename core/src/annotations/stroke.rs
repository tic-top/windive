use std::sync::{Mutex, MutexGuard, PoisonError};

use super::marker::{Marker, cover, layer, levels, shade, spread};
use super::motion::{Path, Point, distance};
use super::pacing::CATCH_UP;
use super::pen::{Nib, Pen, RESTING_PRESSURE, Stamp, ease};
use crate::inspection::geometry::Rect;

const FRAME: f64 = 1.0 / 60.0;
const TICKS_PER_SECOND: f64 = 120.0;
const TICKS_RESERVED: f64 = 4096.0;
const PEN_CELL: u32 = 1;
const MASK_CELL: u32 = 2;
const LAYER_CELL: u32 = 8;

#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Tick {
    pub drawn: f64,
    pub seconds: f64,
    pub left: Option<f64>,
}

#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Lead {
    speed: f64,
    pressure: f64,
    distance: f64,
    seed: u64,
    angle: Option<f64>,
}

#[derive(Debug)]
struct Log {
    ticks: Vec<Tick>,
    lead: Option<Lead>,
    until: f64,
    open: bool,
}

#[derive(Debug)]
pub struct Stroke {
    pub path: Path,
    pub width: f64,
    pub tint: [f64; 4],
    pub height: f64,
    pub speed: f64,
    pub marker: bool,
    pub held: bool,
    pub continues: bool,
    pub seed: u64,
    log: Mutex<Log>,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
struct Brush {
    tick: u64,
    segment: u64,
    drawn: f64,
    x: f64,
    y: f64,
    pen: Pen,
    marker: Marker,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Patch {
    pub x: i32,
    pub y: i32,
    pub width: u32,
    pub height: u32,
    pub cell: u32,
    pub scale: f64,
    pub tint: [f64; 4],
    brush: Brush,
}

struct Route<'a> {
    points: &'a [Point],
    brush: &'a mut Brush,
    target: f64,
    all: bool,
    scale: f64,
}

impl Iterator for Route<'_> {
    type Item = Point;

    fn next(&mut self) -> Option<Point> {
        let next = *self.points.get(self.brush.segment as usize + 1)?;
        let brush = &mut *self.brush;
        let reach = distance((brush.x, brush.y), next);
        let left = self.target - brush.drawn;
        if self.all || reach <= left {
            brush.segment += 1;
            brush.drawn += reach;
            (brush.x, brush.y) = next;
        } else if left > 0.0 {
            let part = left / reach;
            brush.x += (next.0 - brush.x) * part;
            brush.y += (next.1 - brush.y) * part;
            brush.drawn = self.target;
        } else {
            return None;
        }
        Some((brush.x * self.scale, brush.y * self.scale))
    }
}

fn allocated(log: Log) -> Mutex<Log> {
    let log = Mutex::new(log);
    drop(log.lock());
    log
}

fn pool(opacity: f64) -> f64 {
    0.6 + 0.7 / opacity
}

impl Stroke {
    pub fn new(path: Path, width: f64, tint: [f64; 4], height: f64, speed: f64) -> Stroke {
        let seconds = path.length / speed + if tint[3] > 0.0 { pool(tint[3]) } else { 0.0 };
        let ticks = (seconds * TICKS_PER_SECOND).clamp(0.0, TICKS_RESERVED) as usize + 64;
        let log = Log { ticks: Vec::with_capacity(ticks), lead: None, until: path.length, open: true };
        Stroke {
            path,
            width,
            tint,
            height,
            speed,
            marker: false,
            held: false,
            continues: false,
            seed: 0,
            log: allocated(log),
        }
    }

    fn log(&self) -> MutexGuard<'_, Log> {
        self.log.lock().unwrap_or_else(PoisonError::into_inner)
    }

    pub fn started(&self) -> bool {
        !self.log().ticks.is_empty()
    }

    pub fn play(&self, drawn: f64, seconds: f64, lead: impl FnOnce() -> Option<Lead>) {
        let mut log = self.log();
        if log.ticks.is_empty() && self.continues {
            log.lead = lead();
        }
        let left = (!self.held).then_some(self.path.length - drawn);
        log.ticks.push(Tick { drawn, seconds, left });
    }

    pub fn pooling(&self) -> bool {
        if self.marker || self.tint[3] <= 0.0 {
            return false;
        }
        let log = self.log();
        let still = log.ticks.iter().rev().take_while(|tick| tick.drawn >= log.until);
        still.map(|tick| tick.seconds).sum::<f64>() < pool(self.tint[3])
    }

    fn rest(&self, log: &Log) -> impl Iterator<Item = Tick> + use<> {
        let from = log.ticks.last().map_or(0.0, |tick| tick.drawn);
        let (until, length, held) = (log.until, self.path.length, self.held);
        let speed = self.speed.max((until - from) / CATCH_UP);
        let steps = if until > from { ((until - from) / (speed * FRAME)).ceil().max(1.0) } else { 0.0 };
        let steps = (steps as u32).max(u32::from(log.ticks.is_empty()));
        (1..=steps).map(move |step| {
            let drawn = if step == steps { until } else { from + speed * FRAME * f64::from(step) };
            let before = from + speed * FRAME * f64::from(step - 1);
            Tick { drawn, seconds: (drawn - before).max(0.0) / speed, left: (!held).then_some(length - drawn) }
        })
    }

    pub fn finish(&self) {
        let mut log = self.log();
        if log.open {
            let rest = self.rest(&log);
            log.ticks.extend(rest);
            log.open = false;
        }
    }

    pub fn stop(&self, drawn: f64) {
        let mut log = self.log();
        log.until = drawn;
        log.open = false;
    }

    pub fn end(&self) -> Lead {
        let log = self.log();
        let lead = log.lead;
        let (mut speed, mut pressure) = lead.map_or((0.0, RESTING_PRESSURE), |lead| (lead.speed, lead.pressure));
        let mut drawn = 0.0;
        for tick in log.ticks.iter().filter(|tick| tick.seconds > 0.0) {
            let heights = (tick.drawn - drawn) / self.height.max(1.0);
            (speed, pressure) = ease(speed, pressure, heights, tick.seconds);
            drawn = tick.drawn;
        }
        let angle = match self.path.points[..] {
            [.., from, to] => Some((to.1 - from.1).atan2(to.0 - from.0)),
            _ => lead.and_then(|lead| lead.angle),
        };
        let distance = lead.map_or(0.0, |lead| lead.distance) + log.until;
        Lead { speed, pressure, distance, seed: lead.map_or(self.seed, |lead| lead.seed), angle }
    }

    pub fn patch(&self, area: Rect, scale: f64) -> Option<Patch> {
        let margin = self.width / 2.0 + 2.0;
        let fold = |pick: fn(&Point) -> f64| {
            let values = self.path.points.iter().map(pick);
            values.fold((f64::INFINITY, f64::NEG_INFINITY), |(low, high), value| (low.min(value), high.max(value)))
        };
        let side = |(low, high): (f64, f64), from: f64, to: f64| {
            let (low, high) = ((low - margin).max(from) * scale, (high + margin).min(to) * scale);
            (low.floor(), high.ceil())
        };
        let (left, right) = side(fold(|point| point.0), area.x, area.max_x());
        let (top, bottom) = side(fold(|point| point.1), area.y, area.max_y());
        let limit = f64::from(i32::MAX / 2);
        if !(left < right && top < bottom && left > -limit && top > -limit && right < limit && bottom < limit) {
            return None;
        }
        let cell = match (self.marker, self.tint[3] < 1.0) {
            (false, _) => PEN_CELL,
            (true, false) => MASK_CELL,
            (true, true) => LAYER_CELL,
        };
        Some(Patch {
            x: left as i32,
            y: top as i32,
            width: (right - left) as u32,
            height: (bottom - top) as u32,
            cell,
            scale,
            tint: self.tint,
            brush: Brush::default(),
        })
    }

    pub fn paint(&self, patch: &mut Patch, cells: &mut [u8], whole: bool) -> bool {
        if cells.len() < patch.bytes() {
            return false;
        }
        let log = self.log();
        let skipped = patch.brush.tick as usize;
        let played = log.ticks.len();
        for tick in log.ticks.iter().skip(skipped) {
            self.step(&log, *tick, patch, cells);
        }
        if whole && (played == 0 || log.ticks[played - 1].drawn < log.until) {
            for tick in self.rest(&log) {
                self.step(&log, tick, patch, cells);
            }
            return false;
        }
        log.open
    }

    fn step(&self, log: &Log, tick: Tick, patch: &mut Patch, cells: &mut [u8]) {
        let Some(&start) = self.path.points.first() else { return };
        let scale = patch.scale;
        let first = patch.brush.tick == 0;
        let origin = (start.0 * scale, start.1 * scale);
        let mut brush = patch.brush;
        brush.tick += 1;
        if first {
            (brush.x, brush.y) = start;
            brush.marker = Marker::new(origin);
            brush.pen = Pen::new(origin);
        }
        let from = brush.drawn;
        let mut pen = brush.pen;
        let mut marker = brush.marker;
        let all = tick.drawn >= self.path.length;
        let route = Route { points: &self.path.points, brush: &mut brush, target: tick.drawn, all, scale };
        if self.marker {
            let width = (self.width * scale).max(0.5);
            if first && let Some(angle) = log.lead.and_then(|lead| lead.angle) {
                marker.aim(angle, width);
            }
            for point in route {
                patch.mark(&mut marker, point, width, cells);
            }
        } else {
            let nib = Nib {
                width: (self.width * scale).max(0.5),
                concentration: self.tint[3].clamp(0.0, 1.0),
                height: self.height * scale,
                seed: log.lead.map_or(self.seed, |lead| lead.seed),
            };
            let mut put = |stamp: Stamp| patch.press(&stamp, cells);
            if first {
                match log.lead {
                    Some(lead) => {
                        (pen.speed, pen.pressure, pen.distance) = (lead.speed, lead.pressure, lead.distance * scale);
                        pen.resume(&nib);
                    }
                    None => pen.begin(&nib, &mut put),
                }
            }
            let length = (tick.drawn - from).max(0.0) * scale;
            pen.advance(&nib, route, length, tick.left.map(|left| left * scale), tick.seconds, &mut put);
        }
        (brush.pen, brush.marker) = (pen, marker);
        patch.brush = brush;
    }
}

impl Patch {
    pub fn bytes(&self) -> usize {
        self.width as usize * self.height as usize * self.cell as usize
    }

    fn press(&self, stamp: &Stamp, cells: &mut [u8]) {
        let (x, y, reach) = (stamp.x - f64::from(self.x), stamp.y - f64::from(self.y), stamp.reach());
        let side = |at: f64, limit: u32| {
            ((at - reach).floor().max(0.0) as usize, (at + reach).ceil().clamp(0.0, f64::from(limit)) as usize)
        };
        let ((left, right), (top, bottom)) = (side(x, self.width), side(y, self.height));
        for row in top..bottom {
            let line = row * self.width as usize;
            stamp.cover(&mut cells[line + left..line + right], left as f64 + 0.5 - x, row as f64 + 0.5 - y);
        }
    }

    fn mark(&self, marker: &mut Marker, to: Point, width: f64, cells: &mut [u8]) {
        let (x, y) = (f64::from(self.x), f64::from(self.y));
        let Some((outline, before)) = marker.move_to(to, width) else { return };
        let (outline, before) = (outline.moved(-x, -y), before.moved(-x, -y));
        let (columns, rows) = (i64::from(self.width), i64::from(self.height));
        cover(&outline, &before, columns, rows, |span, line, mask| {
            let line = line * self.width as usize;
            let cell = self.cell as usize;
            let cells = &mut cells[(line + span.start) * cell..(line + span.end) * cell];
            if self.cell == MASK_CELL {
                for cell in cells.as_chunks_mut::<2>().0 {
                    *cell = (u16::from_ne_bytes(*cell) | mask).to_ne_bytes();
                }
            } else {
                let each = spread(mask);
                for cell in cells.as_chunks_mut::<8>().0 {
                    *cell = layer(u64::from_ne_bytes(*cell), each).to_ne_bytes();
                }
            }
        });
    }

    fn alpha(&self, levels: &[u32; 16], cells: &[u8], index: usize) -> u8 {
        match self.cell {
            PEN_CELL => cells[index],
            MASK_CELL => {
                let mask = u16::from_ne_bytes([cells[index * 2], cells[index * 2 + 1]]);
                ((mask.count_ones() * 255 + 8) >> 4) as u8
            }
            _ => cells[index * 8..].first_chunk::<8>().map_or(0, |cell| shade(u64::from_ne_bytes(*cell), levels)),
        }
    }

    pub fn lay(&self, cells: &[u8], into: &mut Pixels, erase: bool) {
        if cells.len() < self.bytes() {
            return;
        }
        let levels = levels((self.tint[3] * 255.0).round() as u8);
        let tint =
            [self.tint[2], self.tint[1], self.tint[0], 1.0].map(|tint| if erase { 0.0 } else { tint.clamp(0.0, 1.0) });
        let inks: [[u8; 4]; 256] = std::array::from_fn(|alpha| tint.map(|tint| (tint * alpha as f64).round() as u8));
        let (left, right) = (self.x.max(into.x), (self.x + self.width as i32).min(into.x + into.width as i32));
        let (top, bottom) = (self.y.max(into.y), (self.y + self.height as i32).min(into.y + into.height as i32));
        if left >= right {
            return;
        }
        for y in top..bottom {
            let source = (y - self.y) as usize * self.width as usize;
            let target = (y - into.y) as usize * into.stride;
            let start = target + (left - into.x) as usize * 4;
            let line = &mut into.bytes[start..start + (right - left) as usize * 4];
            for (offset, pixel) in line.as_chunks_mut::<4>().0.iter_mut().enumerate() {
                let alpha = self.alpha(&levels, cells, source + (left - self.x) as usize + offset);
                if alpha == 0 {
                    continue;
                }
                let ink = inks[usize::from(alpha)];
                if alpha == u8::MAX || *pixel == [0; 4] {
                    *pixel = ink;
                    continue;
                }
                let kept = 255 - u32::from(alpha);
                for (value, ink) in pixel.iter_mut().zip(ink) {
                    *value = (u32::from(ink) + (u32::from(*value) * kept + 127) / 255).min(255) as u8;
                }
            }
        }
    }
}

pub struct Pixels<'a> {
    pub x: i32,
    pub y: i32,
    pub width: u32,
    pub height: u32,
    pub stride: usize,
    pub bytes: &'a mut [u8],
}
