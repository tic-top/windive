use std::sync::Arc;

use serde_json::{Map, Value};

use super::board::{Mark, Surface};
use super::platter::shadow_margin;
use crate::inspection::geometry::Rect;

#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub(super) enum Seen {
    #[default]
    New,
    Playing(f64),
    Settled,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, PartialOrd, Ord)]
pub(super) enum Stale {
    Current,
    Redraw,
    Rebuild,
}

impl From<Seen> for Stale {
    fn from(seen: Seen) -> Self {
        match seen {
            Seen::New => Stale::Current,
            Seen::Playing(_) => Stale::Redraw,
            Seen::Settled => Stale::Rebuild,
        }
    }
}

#[derive(Clone, Debug)]
pub(super) enum Reach {
    Whole,
    Below(f64, f64),
    Along(Arc<[(f64, f64)]>),
    Around(Rect),
}

impl Reach {
    pub fn of(value: &Map<String, Value>) -> Reach {
        let field = |key: &str| value.get(key).filter(|value| !value.is_null());
        let numbers = |key: &str| -> Vec<f64> {
            field(key).and_then(Value::as_array).into_iter().flatten().filter_map(Value::as_f64).collect()
        };
        if let Some(points) = field("points").and_then(Value::as_array) {
            return Reach::Along(
                points.iter().filter_map(|point| Some((point.get(0)?.as_f64()?, point.get(1)?.as_f64()?))).collect(),
            );
        }
        if let Some(label) = field("label").filter(|label| label.get("width").is_some())
            && let [x, y] = numbers("at")[..]
        {
            let backed = label.get("background").is_some_and(|fill| !fill.is_null());
            let size = label.get("size").and_then(Value::as_f64).filter(|_| backed).unwrap_or_default();
            let margin = size * 0.7 + shadow_margin(size);
            return Reach::Below(x - margin, y - margin);
        }
        match numbers("rect")[..] {
            [x, y, width, height] => Reach::Around(Rect::new(x, y, width, height)),
            _ => Reach::Whole,
        }
    }
}

#[derive(Clone, Copy, Debug)]
pub(super) struct Area {
    left: f64,
    top: f64,
    right: f64,
    bottom: f64,
}

impl Area {
    pub const EMPTY: Area =
        Area { left: f64::INFINITY, top: f64::INFINITY, right: f64::NEG_INFINITY, bottom: f64::NEG_INFINITY };

    pub fn add(&mut self, x: f64, y: f64) {
        (self.left, self.right) = (self.left.min(x), self.right.max(x));
        (self.top, self.bottom) = (self.top.min(y), self.bottom.max(y));
    }

    fn join(&mut self, other: Area) {
        if other.left <= other.right {
            self.add(other.left, other.top);
            self.add(other.right, other.bottom);
        }
    }

    pub fn grown(self, by: f64) -> Area {
        Area { left: self.left - by, top: self.top - by, right: self.right + by, bottom: self.bottom + by }
    }

    pub fn rect(self) -> Option<Rect> {
        (self.left <= self.right)
            .then(|| Rect::new(self.left, self.top, self.right - self.left, self.bottom - self.top))
    }

    fn pixels(self, width: f64, height: f64) -> Rect {
        let (left, top) = (self.left.floor().max(0.0), self.top.floor().max(0.0));
        let (right, bottom) = (self.right.ceil().min(width.ceil()), self.bottom.ceil().min(height.ceil()));
        if left < right && top < bottom { Rect::new(left, top, right - left, bottom - top) } else { Rect::default() }
    }
}

pub(super) fn along(points: &[(f64, f64)], length: f64, mut put: impl FnMut(f64, f64)) {
    let Some(&first) = points.first() else { return };
    put(first.0, first.1);
    let mut left = length;
    for pair in points.windows(2) {
        let ((ax, ay), (bx, by)) = (pair[0], pair[1]);
        let distance = (bx - ax).hypot(by - ay);
        if distance > left {
            let part = left / distance;
            put(ax + (bx - ax) * part, ay + (by - ay) * part);
            return;
        }
        put(bx, by);
        left -= distance;
    }
}

fn between(points: &[(f64, f64)], from: f64, to: f64) -> Area {
    let mut area = Area::EMPTY;
    if let [(x, y)] = points {
        area.add(*x, *y);
    }
    let mut start = 0.0;
    for pair in points.windows(2) {
        if start > to {
            break;
        }
        let ((ax, ay), (bx, by)) = (pair[0], pair[1]);
        let distance = (bx - ax).hypot(by - ay);
        if start + distance >= from {
            for length in [from, to] {
                let part = if distance > 0.0 { ((length - start) / distance).clamp(0.0, 1.0) } else { 0.0 };
                area.add(ax + (bx - ax) * part, ay + (by - ay) * part);
            }
        }
        start += distance;
    }
    area
}

impl Mark {
    fn changed(&self, from: f64, to: f64, whole: Area) -> Area {
        let margin = self.width / 2.0 + 2.0;
        let (dx, dy) = self.offset;
        let area = match &self.reach {
            Reach::Whole => return whole,
            Reach::Below(x, y) => return Area { left: x - 2.0 + dx, top: y - 2.0 + dy, ..whole },
            Reach::Along(points) => between(points, from, to).grown(margin),
            Reach::Around(rect) => {
                Area { left: rect.x, top: rect.y, right: rect.max_x(), bottom: rect.max_y() }.grown(margin)
            }
        };
        Area { left: area.left + dx, top: area.top + dy, right: area.right + dx, bottom: area.bottom + dy }
    }
}

#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Step {
    pub from: u32,
    pub until: u32,
    pub rebuild: bool,
}

#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Plan {
    pub shapes: Step,
    pub ink: Step,
    pub dirty: Rect,
    pub live: bool,
}

impl Surface {
    pub fn plan(&mut self, fresh: bool, width: f64, height: f64) -> Plan {
        let whole = Area { left: 0.0, top: 0.0, right: width, bottom: height };
        let mut dirty = Area::EMPTY;
        let mut everything = fresh || std::mem::take(&mut self.outlined);
        if let Some(moved) = self.regions.moved.take() {
            dirty.add(moved.x, moved.y);
            dirty.add(moved.max_x(), moved.max_y());
        }
        if let Some((moved, labels)) = self.writers.cursors.dirty() {
            let shifts = labels.into_iter().flatten().map(|key| self.displacement(key));
            for (dx, dy) in std::iter::once((0.0, 0.0)).chain(shifts) {
                dirty.add(moved.x + dx, moved.y + dy);
                dirty.add(moved.max_x() + dx, moved.max_y() + dy);
            }
        }
        for (x, y) in &self.selection {
            dirty.add(x - 1.0, y - 1.0);
            dirty.add(x + 1.0, y + 1.0);
        }
        let settled = self.regions.settled;
        let live = self.live();
        if std::mem::replace(&mut self.regions.live, live) != live && !self.regions.list.is_empty() {
            self.stale[1] = Stale::Rebuild;
        }
        let mut steps = [Step::default(); 2];
        for (layer, step) in steps.iter_mut().enumerate() {
            let stale = std::mem::replace(&mut self.stale[layer], Stale::Current);
            step.rebuild = fresh || stale == Stale::Rebuild;
            everything |= stale != Stale::Current;
            let mut waiting = false;
            let drawn = |mark: &&mut Mark| usize::from(mark.ink) == layer && (layer == 0 || mark.key > settled);
            for mark in self.marks.iter_mut().filter(drawn) {
                if step.rebuild {
                    mark.seen = Seen::New;
                }
                let before = match mark.seen {
                    Seen::Settled => {
                        step.from += 1;
                        step.until += 1;
                        continue;
                    }
                    Seen::Playing(drawn) => drawn,
                    Seen::New => 0.0,
                };
                let drawn = mark.motion.map_or(f64::INFINITY, |motion| motion.shown());
                let wet = std::mem::take(&mut mark.wet);
                waiting |= mark.motion.is_some();
                if (before < drawn || wet) && !everything {
                    dirty.join(mark.changed(before, drawn, whole));
                }
                if waiting {
                    mark.seen = Seen::Playing(drawn);
                } else {
                    mark.seen = Seen::Settled;
                    step.until += 1;
                }
            }
        }
        let [shapes, ink] = steps;
        Plan { shapes, ink, dirty: if everything { whole } else { dirty }.pixels(width, height), live }
    }

    pub fn path(&self, key: u64, put: impl FnMut(f64, f64)) {
        let Some(mark) = self.marks.iter().find(|mark| mark.key == key) else { return };
        if let Reach::Along(points) = &mark.reach {
            along(points, mark.motion.map_or(f64::INFINITY, |motion| motion.shown()), put);
        }
    }
}
