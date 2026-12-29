use std::collections::{BTreeMap, HashMap};

use serde_json::{Value, json};

use super::board::{Mark, Surface};
use super::closing::{Moved, avoid, clamp_into, numbers, platter};
use super::platter::shadow_margin;
use super::writer::has_platter;
use super::windows::{encloses, grown, integral, intersection, meets, middle, shifted, union};
use crate::flight::spring::Spring;
use crate::inspection::geometry::Rect;

pub const GAP: f64 = 12.0;
const NEAREST: usize = 12;
const SPRING: Spring = Spring::new(0.34, 0.74);
const SETTLING: f64 = 0.701_557_163_981_301_3;

#[derive(Clone, Debug, PartialEq)]
pub struct Placement {
    pub viewport: Rect,
    pub composers: Vec<Rect>,
    pub gap: f64,
}

fn empty(rect: Rect) -> bool {
    rect.width == 0.0 || rect.height == 0.0 || !rect.finite()
}

fn distance(a: Rect, b: Rect) -> f64 {
    let ((ax, ay), (bx, by)) = (middle(a), middle(b));
    (ax - bx).hypot(ay - by)
}

fn nearest(obstacles: &[Rect], wanted: Rect, viewport: Rect) -> Option<Rect> {
    if wanted.width > viewport.width || wanted.height > viewport.height {
        return None;
    }
    let x = clamp_into(wanted.x, viewport.x, viewport.max_x() - wanted.width);
    let y = clamp_into(wanted.y, viewport.y, viewport.max_y() - wanted.height);
    avoid(Rect::new(x, y, wanted.width, wanted.height), viewport, obstacles)
}

fn blocked(placement: &Placement) -> Vec<Rect> {
    placement.composers.iter().map(|composer| integral(grown(*composer, placement.gap))).collect()
}

fn touches(blocked: &[Rect], rect: Rect) -> bool {
    !empty(rect) && blocked.iter().any(|block| intersection(*block, rect).is_some())
}

pub fn offsets(placement: &Placement, rects: &[Rect], linked: &[bool], forced: &[bool]) -> Vec<(f64, f64)> {
    let gap = placement.gap;
    let blocked = blocked(placement);
    let member = |set: &[bool], index: usize| set.get(index).copied().unwrap_or(false);
    let links = linked.iter().any(|linked| *linked);
    let mut moved = rects.to_vec();
    let mut result = vec![(0.0, 0.0); rects.len()];
    for first in 0..rects.len() {
        if result[first] != (0.0, 0.0) {
            continue;
        }
        if !touches(&blocked, rects[first]) && !member(forced, first) {
            continue;
        }
        let (mut group, mut pending, mut around) = (vec![first], vec![first], integral(rects[first]));
        while links && let Some(from) = pending.pop() {
            let reach = grown(rects[from], 2.0 * gap);
            for other in 0..rects.len() {
                let joins = !group.contains(&other)
                    && result[other] == (0.0, 0.0)
                    && (member(linked, from) || member(linked, other))
                    && !empty(rects[other])
                    && meets(reach, rects[other]);
                if joins {
                    group.push(other);
                    pending.push(other);
                    around = union(around, integral(rects[other]));
                }
            }
        }
        let others: Vec<Rect> = (0..rects.len())
            .filter(|index| !group.contains(index) && !empty(moved[*index]))
            .map(|index| grown(moved[index], gap))
            .collect();
        let mut obstacles: Vec<Rect> = blocked.iter().chain(&others).copied().collect();
        obstacles.sort_by(|a, b| a.y.total_cmp(&b.y));
        let mut pushed = around;
        for obstacle in &obstacles {
            if intersection(pushed, *obstacle).is_some() {
                pushed.y = obstacle.max_y().ceil();
            }
        }
        let spot = if encloses(placement.viewport, pushed) {
            pushed
        } else {
            let found = nearest(&blocked, around, placement.viewport)
                .or_else(|| nearest(&placement.composers, around, placement.viewport));
            let Some(mut spot) = found else { continue };
            if others.iter().any(|other| meets(*other, spot)) {
                let mut near = others.clone();
                near.sort_by(|a, b| distance(*a, spot).total_cmp(&distance(*b, spot)));
                let against: Vec<Rect> = blocked.iter().copied().chain(near.into_iter().take(NEAREST)).collect();
                spot = nearest(&against, around, placement.viewport).unwrap_or(spot);
            }
            spot
        };
        let by = (spot.x - around.x, spot.y - around.y);
        for index in group {
            moved[index] = shifted(rects[index], by);
            result[index] = by;
        }
    }
    result
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct PlatterSpring {
    pub start: f64,
    pub initial_x: f64,
    pub initial_y: f64,
    pub velocity_x: f64,
    pub velocity_y: f64,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct PlatterOffset {
    pub x: f64,
    pub y: f64,
    pub settled: bool,
}

impl PlatterSpring {
    fn moving(&self, now: f64) -> Option<[(f64, f64); 2]> {
        if now.partial_cmp(&(self.start + SETTLING)) != Some(std::cmp::Ordering::Less) {
            return None;
        }
        let elapsed = (now - self.start).max(0.0);
        let axis = |mut value: f64, mut velocity: f64| {
            SPRING.update(&mut value, &mut velocity, 0.0, elapsed);
            (value, velocity)
        };
        let ((x, speed_x), (y, speed_y)) = (axis(self.initial_x, self.velocity_x), axis(self.initial_y, self.velocity_y));
        Some([(x, y), (speed_x, speed_y)])
    }

    pub fn offset(&self, now: f64) -> PlatterOffset {
        match self.moving(now) {
            Some([(x, y), _]) => PlatterOffset { x, y, settled: false },
            None => PlatterOffset { x: 0.0, y: 0.0, settled: true },
        }
    }

    pub fn retarget(previous: Option<&PlatterSpring>, (dx, dy): (f64, f64), now: f64) -> PlatterSpring {
        let [(x, y), (speed_x, speed_y)] = previous.and_then(|spring| spring.moving(now)).unwrap_or_default();
        PlatterSpring { start: now, initial_x: x - dx, initial_y: y - dy, velocity_x: speed_x, velocity_y: speed_y }
    }

    pub fn json(&self) -> Value {
        json!({"start": self.start, "initial": [self.initial_x, self.initial_y],
               "velocity": [self.velocity_x, self.velocity_y]})
    }
}

#[derive(Clone, Debug, PartialEq)]
pub struct Composers {
    pub visible: Rect,
    pub rects: Vec<Rect>,
    pub reduced: bool,
}

#[derive(Debug, Default)]
pub(super) struct Avoidance {
    pending: bool,
    springs: BTreeMap<u64, PlatterSpring>,
    placed: Vec<(u64, Rect)>,
    skipped: bool,
}

fn platter_rect(mark: &Mark) -> Option<Rect> {
    platter(mark).map(|(rect, _)| rect)
}

fn label_at(mark: &Mark) -> Option<(f64, f64)> {
    if mark.ink || mark.value.get("shape").and_then(Value::as_str) != Some("label") {
        return None;
    }
    numbers(mark, "at").map(|[x, y]| (x, y))
}

fn platters(surface: &Surface) -> Vec<(u64, Rect)> {
    surface.marks.iter().filter_map(|mark| Some((mark.key, platter_rect(mark)?))).collect()
}

fn layout(surface: &Surface) -> Vec<(u64, Rect)> {
    let at = |mark: &Mark| label_at(mark).map(|(x, y)| Rect::new(x, y, 0.0, 0.0));
    let shapes = surface.marks.iter().filter_map(|mark| Some((mark.key, platter_rect(mark).or_else(|| at(mark))?)));
    shapes.chain(inks(surface).into_iter().map(|ink| (ink.key, ink.rect))).collect()
}

type Move = (Vec<u64>, (f64, f64), Option<PlatterSpring>);

#[derive(Clone, Copy, Debug)]
struct Ink {
    key: u64,
    rect: Rect,
    area: Option<Rect>,
    text: bool,
    erases: bool,
    live: bool,
    by: (f64, f64),
    region: Option<usize>,
}

fn ink_rect(surface: &Surface, mark: &Mark, by: (f64, f64), live: bool) -> Rect {
    let Some(label) = mark.value.get("label").filter(|_| !mark.erases) else {
        let drawn = mark.bounds().filter(|_| !mark.erases).and_then(|rect| intersection(integral(rect), surface.area()));
        return drawn.map_or_else(Rect::default, |rect| shifted(rect, by));
    };
    let opening = surface.writers.cursors.opening(mark.key).filter(|_| live && mark.motion.is_some());
    let margin = shadow_margin(label.get("size").and_then(Value::as_f64).unwrap_or_default());
    let body = || mark.extent.map(|extent| grown(extent, -margin)).or_else(|| mark.bounds());
    let body = opening.or_else(|| has_platter(mark).then(body).flatten());
    body.map_or_else(Rect::default, |rect| shifted(rect, by))
}

fn inks(surface: &Surface) -> Vec<Ink> {
    let area = surface.area();
    let mut items = Vec::new();
    let marks: HashMap<u64, &Mark> = surface.marks.iter().map(|mark| (mark.key, mark)).collect();
    let item = |mark: &Mark, by: (f64, f64), live: bool, region: Option<usize>| Ink {
        key: mark.key,
        rect: ink_rect(surface, mark, by, live),
        area: mark.bounds().map(|rect| shifted(rect, by)),
        text: mark.value.contains_key("label"),
        erases: mark.erases,
        live,
        by,
        region,
    };
    for (index, region) in surface.regions.list.iter().enumerate() {
        if region.apart(area) {
            continue;
        }
        for member in &region.members {
            let by = (member.dx + region.offset.0, member.dy + region.offset.1);
            items.extend(marks.get(&member.key).map(|mark| item(mark, by, false, Some(index))));
        }
    }
    let live = surface
        .marks
        .iter()
        .filter(|mark| mark.ink && mark.key > surface.regions.settled && !surface.regions.holds(mark.key));
    items.extend(live.map(|mark| item(mark, mark.offset, true, None)));
    items
}

fn ink_offsets(placement: &Placement, surface: &Surface, items: &[Ink]) -> Vec<(f64, f64)> {
    let blocked = blocked(placement);
    let grouped = items.iter().any(|item| item.region.is_some() && touches(&blocked, item.rect));
    if !surface.regions.list.is_empty() && !grouped {
        return vec![(0.0, 0.0); items.len()];
    }
    let rects: Vec<Rect> = items.iter().map(|item| item.rect).collect();
    let linked: Vec<bool> = items.iter().map(|item| !item.text && !empty(item.rect)).collect();
    let back = |item: &Ink| shifted(item.rect, (-item.by.0, -item.by.1));
    let forced: Vec<bool> = items
        .iter()
        .enumerate()
        .map(|(index, item)| {
            let pushed = |earlier: &Ink| {
                earlier.text && meets(earlier.rect, item.rect) && !meets(back(earlier), back(item)) && !empty(earlier.rect)
            };
            item.live
                && item.by != (0.0, 0.0)
                && !empty(item.rect)
                && (!encloses(placement.viewport, item.rect) || item.text && items[..index].iter().any(pushed))
        })
        .collect();
    let mut deltas = offsets(placement, &rects, &linked, &forced);
    for (index, eraser) in items.iter().enumerate().filter(|(_, item)| item.erases) {
        let Some(area) = eraser.area else { continue };
        let erased = items.iter().zip(&deltas).filter(|(item, _)| {
            !item.erases
                && item.key < eraser.key
                && (eraser.region.is_none() || item.region == eraser.region)
                && item.area.is_some_and(|other| meets(other, area))
        });
        let mut moves = erased.map(|(_, by)| *by);
        if let Some(first) = moves.next()
            && first != (0.0, 0.0)
            && moves.all(|by| by == first)
        {
            deltas[index] = first;
        }
    }
    deltas
}

fn placement(composers: &Composers, bounds: Rect, density: f64) -> Option<Placement> {
    let viewport = intersection(composers.visible, bounds)?;
    let rects = composers.rects.iter().filter(|rect| meets(**rect, viewport));
    let local = |rect: Rect| shifted(rect, (-bounds.x, -bounds.y));
    Some(Placement { viewport: local(viewport), composers: rects.map(|rect| local(*rect)).collect(), gap: GAP * density })
}

impl Avoidance {
    pub fn forget(&mut self) {
        *self = Avoidance::default();
    }

    pub fn wanted(&self, surface: &Surface, dragging: bool) -> bool {
        let released = self.skipped && surface.selection.is_empty() && surface.floating.is_none();
        !dragging && (self.pending || released || layout(surface) != self.placed)
    }

    pub fn place(
        &mut self,
        surface: &mut Surface,
        composers: Composers,
        frame: Option<(Rect, f64)>,
        now: f64,
        mut each: impl FnMut(Moved, Option<PlatterSpring>),
    ) {
        let reduced = composers.reduced;
        let placement = frame.and_then(|(bounds, density)| placement(&composers, bounds, density));
        self.pending = frame.is_none();
        self.springs.retain(|_, spring| !spring.offset(now).settled);
        self.skipped = placement.is_some() && (!surface.selection.is_empty() || surface.floating.is_some());
        if let Some(placement) = placement {
            let platters = platters(surface);
            let rects: Vec<Rect> = platters.iter().map(|(_, rect)| *rect).collect();
            for ((key, _), by) in platters.iter().zip(offsets(&placement, &rects, &[], &[])) {
                if by == (0.0, 0.0) {
                    continue;
                }
                let spring = (!reduced).then(|| PlatterSpring::retarget(self.springs.get(key), by, now));
                self.move_group(surface, surface.platter_group(*key), by, spring, &mut each);
            }
            self.follow_platters(surface, &mut each);
            if !self.skipped {
                self.displace_ink(surface, &placement, reduced, now, &mut each);
            }
        }
        self.placed = layout(surface);
    }

    fn displace_ink(
        &mut self,
        surface: &mut Surface,
        placement: &Placement,
        reduced: bool,
        now: f64,
        each: &mut impl FnMut(Moved, Option<PlatterSpring>),
    ) {
        let items = inks(surface);
        let deltas = ink_offsets(placement, surface, &items);
        let mut moves: Vec<Move> = Vec::new();
        let mut displaced = Vec::new();
        for (item, by) in items.iter().zip(deltas).filter(|(_, by)| *by != (0.0, 0.0)) {
            displaced.push((item.key, item.region, by));
            if displaced[..displaced.len() - 1].iter().any(|(key, ..)| *key == item.key) {
                continue;
            }
            let spring = (!reduced).then(|| PlatterSpring::retarget(self.springs.get(&item.key), by, now));
            match spring {
                Some(spring) => self.springs.insert(item.key, spring),
                None => self.springs.remove(&item.key),
            };
            match moves.last_mut() {
                Some((keys, last, same)) if *last == by && *same == spring => keys.push(item.key),
                _ => moves.push((vec![item.key], by, spring)),
            }
        }
        surface.displace_ink(&displaced);
        for (keys, by, spring) in moves {
            each(Moved { keys, by, front: false }, spring);
        }
    }

    fn move_group(
        &mut self,
        surface: &mut Surface,
        keys: Vec<u64>,
        by: (f64, f64),
        spring: Option<PlatterSpring>,
        each: &mut impl FnMut(Moved, Option<PlatterSpring>),
    ) {
        for key in &keys {
            match spring {
                Some(spring) => self.springs.insert(*key, spring),
                None => self.springs.remove(key),
            };
        }
        let moved = Moved { keys, by, front: false };
        surface.displace(&moved);
        each(moved, spring);
    }

    fn follow_platters(&mut self, surface: &mut Surface, each: &mut impl FnMut(Moved, Option<PlatterSpring>)) {
        let mut platter: Option<(u64, Rect, (f64, f64))> = None;
        let mut lagging = Vec::new();
        for mark in &surface.marks {
            if let Some(rect) = platter_rect(mark) {
                platter = Some((mark.key, shifted(rect, (-mark.shift.0, -mark.shift.1)), mark.shift));
            } else if let (Some((owner, base, shift)), Some((x, y))) = (platter, label_at(mark))
                && mark.shift != shift
                && base.contains(x - mark.shift.0, y - mark.shift.1)
            {
                lagging.push((owner, mark.key, (shift.0 - mark.shift.0, shift.1 - mark.shift.1)));
            }
        }
        for (owner, key, by) in lagging {
            let spring = self.springs.get(&owner).copied();
            self.move_group(surface, vec![key], by, spring, each);
        }
    }
}
