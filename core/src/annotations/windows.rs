use std::collections::HashMap;

use serde_json::{Value, json};

use super::board::{Mark, Surface};
use super::exposure::touches;
use super::layers::{Area, Reach, Stale};
use crate::inspection::geometry::Rect;

pub const SLOW: f64 = 0.064;
const FAST_FOR: f64 = 0.5;
const REACH: f64 = 24.0;
const WIDER_REACH: f64 = 48.0;
const PAUSE: f64 = 1.0;
const RESIZED: f64 = 0.01;
const MARGIN: f64 = 2.0;
const GLYPH_WIDTH: f64 = 0.62;

#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Window {
    pub id: u64,
    pub rect: Rect,
    pub normal: bool,
    pub covers: bool,
}

#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Follow {
    pub redraw: bool,
    pub regrouped: bool,
    pub wait: Option<f64>,
}

#[derive(Clone, Copy, Debug, PartialEq)]
pub(super) struct Member {
    pub key: u64,
    pub dx: f64,
    pub dy: f64,
}

#[derive(Clone, Debug)]
pub struct Region {
    pub id: u64,
    pub(super) members: Vec<Member>,
    cuts: Vec<(u64, Rect)>,
    pub rect: Rect,
    pub offset: (f64, f64),
    pub covers: Vec<Rect>,
    pub hidden: bool,
    owner: Option<Window>,
    attached: Option<Window>,
}

impl Region {
    pub(super) fn placed(&self) -> Rect {
        shifted(self.rect, self.offset)
    }

    pub(super) fn buried(&self) -> bool {
        self.hidden || self.covers.iter().any(|cover| encloses(*cover, self.placed()))
    }

    pub(super) fn apart(&self, area: Rect) -> bool {
        self.hidden || !self.covers.is_empty() || !encloses(area, self.placed())
    }

    pub(super) fn owned(&self) -> bool {
        self.owner.is_some()
    }

    fn holds(&self, key: u64) -> bool {
        self.members.iter().any(|member| member.key == key)
    }

    fn unmoved(&self) -> bool {
        self.offset == (0.0, 0.0) && self.members.iter().all(|member| (member.dx, member.dy) == (0.0, 0.0))
    }

    pub fn json(&self) -> Value {
        let marks: Vec<Value> = self.members.iter().map(|member| json!([member.key, member.dx, member.dy])).collect();
        let after = |key: u64| self.members.iter().position(|member| member.key == key);
        let cuts: Vec<Value> = self
            .cuts
            .iter()
            .filter_map(|(key, rect)| Some(json!([after(*key)?, rect.x, rect.y, rect.width, rect.height])))
            .collect();
        json!({"region": self.id, "rect": rect_json(self.rect), "marks": marks, "cuts": cuts})
    }

    pub fn placement(&self) -> Value {
        let covers: Vec<Value> = self.covers.iter().map(|cover| rect_json(*cover)).collect();
        json!({"region": self.id, "offset": [self.offset.0, self.offset.1], "hidden": self.hidden, "covers": covers,
               "window": self.owner.map(|owner| owner.id)})
    }
}

fn rect_json(rect: Rect) -> Value {
    json!([rect.x, rect.y, rect.width, rect.height])
}

pub(super) fn shifted(rect: Rect, (dx, dy): (f64, f64)) -> Rect {
    Rect::new(rect.x + dx, rect.y + dy, rect.width, rect.height)
}

pub(super) fn middle(rect: Rect) -> (f64, f64) {
    (rect.x + rect.width / 2.0, rect.y + rect.height / 2.0)
}

pub(super) fn intersection(a: Rect, b: Rect) -> Option<Rect> {
    let (left, top) = (a.x.max(b.x), a.y.max(b.y));
    let (right, bottom) = (a.max_x().min(b.max_x()), a.max_y().min(b.max_y()));
    (left < right && top < bottom).then(|| Rect::new(left, top, right - left, bottom - top))
}

pub(super) fn encloses(outer: Rect, inner: Rect) -> bool {
    outer.x <= inner.x && outer.y <= inner.y && outer.max_x() >= inner.max_x() && outer.max_y() >= inner.max_y()
}

pub(super) fn union(a: Rect, b: Rect) -> Rect {
    let (left, top) = (a.x.min(b.x), a.y.min(b.y));
    Rect::new(left, top, a.max_x().max(b.max_x()) - left, a.max_y().max(b.max_y()) - top)
}

pub(super) fn grown(rect: Rect, by: f64) -> Rect {
    Rect::new(rect.x - by, rect.y - by, rect.width + 2.0 * by, rect.height + 2.0 * by)
}

pub(super) fn integral(rect: Rect) -> Rect {
    let (left, top) = (rect.x.floor(), rect.y.floor());
    Rect::new(left, top, rect.max_x().ceil() - left, rect.max_y().ceil() - top)
}

pub(super) fn meets(a: Rect, b: Rect) -> bool {
    !(a.max_x() <= b.x || b.max_x() <= a.x || a.max_y() <= b.y || b.max_y() <= a.y)
}

fn close(a: Rect, b: Rect) -> bool {
    intersection(grown(a, REACH), b).is_some()
}

impl Mark {
    pub(super) fn bounds(&self) -> Option<Rect> {
        let mut area = Area::EMPTY;
        match (&self.extent, &self.reach) {
            (Some(extent), _) => return Some(*extent),
            (None, Reach::Along(points)) => points.iter().for_each(|(x, y)| area.add(*x, *y)),
            (None, Reach::Around(rect)) => {
                area.add(rect.x, rect.y);
                area.add(rect.max_x(), rect.max_y());
            }
            (None, Reach::Below(x, y)) => {
                let (width, height) = self.written()?;
                area.add(*x, *y);
                area.add(x + width, y + height);
            }
            (None, Reach::Whole) => return None,
        }
        area.grown(self.width / 2.0).rect()
    }

    fn written(&self) -> Option<(f64, f64)> {
        let label = self.value.get("label")?;
        let number = |key: &str| label.get(key).and_then(Value::as_f64);
        let (size, limit) = (number("size")?, number("width")?);
        let (mut widest, mut lines) = (0.0_f64, 0.0);
        for line in label.get("text")?.as_str()?.split('\n') {
            let width = line.chars().count() as f64 * size * GLYPH_WIDTH + 12.0;
            widest = widest.max(width.min(limit));
            lines += (width / limit).ceil().max(1.0);
        }
        Some((widest, lines * size * number("lineHeight")? + 6.0))
    }
}

#[derive(Debug)]
struct Cluster {
    regions: Vec<usize>,
    marks: Vec<u64>,
    rect: Rect,
    owner: Option<Window>,
    times: Option<(f64, f64)>,
}

impl Cluster {
    fn new(regions: Vec<usize>, marks: Vec<u64>, rect: Rect) -> Self {
        Cluster { regions, marks, rect, owner: None, times: None }
    }

    fn belongs_with(&self, other: &Cluster) -> bool {
        let same = self.owner.zip(other.owner).is_some_and(|(a, b)| a.id == b.id);
        let together = self.times.zip(other.times).is_some_and(|((start, end), (other_start, other_end))| {
            start <= other_end + PAUSE && other_start <= end + PAUSE
        });
        same && together && intersection(grown(self.rect, WIDER_REACH), other.rect).is_some()
    }
}

fn gather(clusters: &mut Vec<Cluster>, start: &[Window], origin: (f64, f64)) {
    let front = |rect: Rect| {
        let (x, y) = middle(rect);
        start.iter().find(|window| window.covers && window.rect.contains(x, y)).map(|window| window.id)
    };
    let mut first = 0;
    while first < clusters.len() {
        let joined = (first + 1..clusters.len()).find(|&second| {
            let (a, b) = (&clusters[first], &clusters[second]);
            let whole = union(a.rect, b.rect);
            let placed = shifted(whole, origin);
            let others = clusters.iter().enumerate().filter(|(index, _)| ![first, second].contains(index));
            a.belongs_with(b)
                && a.owner.is_some_and(|owner| encloses(owner.rect, placed) && front(placed) == Some(owner.id))
                && others.map(|(_, other)| other.rect).all(|rect| intersection(rect, whole).is_none())
        });
        let Some(second) = joined else {
            first += 1;
            continue;
        };
        let mut other = clusters.remove(second);
        let cluster = &mut clusters[first];
        cluster.rect = union(cluster.rect, other.rect);
        cluster.regions.append(&mut other.regions);
        cluster.marks.append(&mut other.marks);
        cluster.times = cluster.times.zip(other.times).map(|(a, b)| (a.0.min(b.0), a.1.max(b.1)));
    }
}

#[derive(Debug, Default)]
pub(super) struct Regions {
    pub list: Vec<Region>,
    pub settled: u64,
    pub changed: bool,
    pub dropped: Vec<u64>,
    pub unmeasured: Vec<u64>,
    pub moved: Option<Rect>,
    pub live: bool,
    serial: u64,
    start: Vec<Window>,
    clusters: Vec<Cluster>,
    scratch: Vec<Rect>,
}

impl Regions {
    pub fn displacement(&self, key: u64) -> Option<(f64, f64)> {
        self.list.iter().find_map(|region| {
            let member = region.members.iter().find(|member| member.key == key)?;
            Some((member.dx + region.offset.0, member.dy + region.offset.1))
        })
    }

    pub fn holds(&self, key: u64) -> bool {
        self.list.iter().any(|region| region.holds(key))
    }

    fn next(&mut self) -> u64 {
        self.serial += 1;
        self.serial
    }

    pub fn renew(&mut self, touched: &[u64]) {
        for index in 0..self.list.len() {
            let before = self.unmeasured.len();
            let members = self.list[index].members.iter().map(|member| member.key);
            self.unmeasured.extend(members.filter(|key| touched.contains(key)));
            if self.unmeasured.len() != before {
                self.list[index].id = self.next();
                self.changed = true;
            }
        }
    }
}

enum Place {
    Missing,
    Resized,
    At { offset: (f64, f64), front: usize, window: Option<Window> },
}

fn place(region: &Region, windows: &[Window]) -> Place {
    let Some(owner) = region.owner else {
        return Place::At { offset: region.offset, front: windows.len(), window: None };
    };
    let Some(front) = windows.iter().position(|window| window.id == owner.id) else { return Place::Missing };
    let (now, before) = (windows[front], region.attached.unwrap_or(owner).rect);
    let changed = |now: f64, before: f64| (now - before).abs() > RESIZED * before;
    if changed(now.rect.width, before.width) || changed(now.rect.height, before.height) {
        return Place::Resized;
    }
    let offset = (region.offset.0 + now.rect.x - owner.rect.x, region.offset.1 + now.rect.y - owner.rect.y);
    Place::At { offset, front, window: Some(now) }
}

fn covering(rect: Rect, windows: &[Window], origin: (f64, f64), mut each: impl FnMut(usize, Rect)) {
    for (index, window) in windows.iter().enumerate().filter(|(_, window)| window.covers) {
        if let Some(shared) = intersection(shifted(window.rect, (-origin.0, -origin.1)), rect) {
            each(index, shared);
        }
    }
}

fn beneath(
    rect: Rect,
    start: &[Window],
    windows: &[Window],
    origin: (f64, f64),
    mut each: impl FnMut(Window, Option<(usize, f64, f64)>),
) {
    let (x, y) = middle(shifted(rect, origin));
    for window in start.iter().filter(|window| window.rect.contains(x, y)) {
        match windows.iter().position(|now| now.id == window.id) {
            Some(index) => {
                let now = windows[index].rect;
                each(*window, Some((index, x + now.x - window.rect.x, y + now.y - window.rect.y)));
            }
            None if window.normal => each(*window, None),
            None => {}
        }
    }
}

impl Surface {
    pub fn displacement(&self, key: u64) -> (f64, f64) {
        let own = || self.marks.iter().find(|mark| mark.key == key).map(|mark| mark.offset);
        self.regions.displacement(key).or_else(own).unwrap_or_default()
    }

    pub fn live(&self) -> bool {
        self.marks.iter().any(|mark| mark.ink && mark.key > self.regions.settled)
    }

    pub fn busy(&self) -> bool {
        !self.selection.is_empty()
            || self.tools.values().any(|pen| pen.held)
            || self.marks.iter().any(|mark| mark.motion.is_some())
    }

    fn settling(&self) -> bool {
        self.live() && !self.busy()
    }

    pub fn begin(&mut self, windows: &[Window]) {
        if !self.live() {
            self.regions.start.clear();
            self.regions.start.extend_from_slice(windows);
        }
    }

    pub fn area(&self) -> Rect {
        Rect::new(0.0, 0.0, self.extent.0, self.extent.1)
    }

    pub fn measured(&mut self, key: u64, extent: Rect) {
        let Some(mark) = self.marks.iter_mut().find(|mark| mark.key == key) else { return };
        if mark.extent.replace(extent) == Some(extent) {
            return;
        }
        let Some(index) = self.regions.list.iter().position(|region| region.holds(key)) else { return };
        if let Some(rect) = self.framed(&self.regions.list[index]).filter(|rect| *rect != self.regions.list[index].rect) {
            self.regions.list[index].rect = rect;
            self.regions.list[index].id = self.regions.next();
            self.regions.changed = true;
            self.stale[1] = Stale::Rebuild;
        }
    }

    fn framed(&self, region: &Region) -> Option<Rect> {
        let marks: HashMap<u64, &Mark> =
            self.marks.iter().filter(|mark| !mark.erases).map(|mark| (mark.key, mark)).collect();
        let drawn = region.members.iter().filter_map(|member| {
            Some(shifted(marks.get(&member.key)?.bounds()?, (member.dx, member.dy)))
        });
        drawn.reduce(union).and_then(|rect| pixels(rect, self.area()))
    }

    pub(super) fn displace_ink(&mut self, moves: &[(u64, Option<usize>, (f64, f64))]) {
        if moves.is_empty() {
            return;
        }
        self.stale[1] = Stale::Rebuild;
        let mut touched: Vec<usize> = Vec::new();
        for &(key, region, (dx, dy)) in moves {
            let Some(index) = region else {
                if let Some(mark) = self.marks.iter_mut().find(|mark| mark.key == key) {
                    mark.offset = (mark.offset.0 + dx, mark.offset.1 + dy);
                }
                continue;
            };
            for member in self.regions.list[index].members.iter_mut().filter(|member| member.key == key) {
                (member.dx, member.dy) = (member.dx + dx, member.dy + dy);
            }
            if !touched.contains(&index) {
                touched.push(index);
            }
        }
        for index in touched {
            let rect = self.framed(&self.regions.list[index]);
            let id = self.regions.next();
            let region = &mut self.regions.list[index];
            region.rect = rect.unwrap_or(region.rect);
            region.id = id;
            self.regions.changed = true;
        }
    }

    fn cluster(&mut self) {
        let mut items: Vec<Cluster> = Vec::new();
        let mut alone: Vec<Cluster> = Vec::new();
        for (index, region) in self.regions.list.iter().enumerate() {
            let cluster = Cluster::new(vec![index], Vec::new(), region.placed());
            if !region.apart(self.area()) {
                items.push(cluster);
            } else if region.owner.is_none() {
                alone.push(cluster);
            }
        }
        for mark in self.marks.iter().filter(|mark| mark.ink && !mark.erases && mark.key > self.regions.settled) {
            let Some(rect) = mark.bounds().map(|bounds| shifted(bounds, mark.offset)) else { continue };
            items.push(Cluster::new(Vec::new(), vec![mark.key], rect));
        }
        let mut waiting: Vec<bool> = vec![true; items.len()];
        let mut clusters = Vec::new();
        for first in 0..items.len() {
            if !std::mem::take(&mut waiting[first]) {
                continue;
            }
            let (mut group, mut index) = (vec![first], 0);
            while index < group.len() {
                let rect = items[group[index]].rect;
                for other in 0..items.len() {
                    if waiting[other] && close(rect, items[other].rect) {
                        waiting[other] = false;
                        group.push(other);
                    }
                }
                index += 1;
            }
            let mut cluster = Cluster::new(Vec::new(), Vec::new(), items[first].rect);
            for item in group {
                cluster.rect = union(cluster.rect, items[item].rect);
                cluster.regions.append(&mut items[item].regions);
                cluster.marks.append(&mut items[item].marks);
            }
            clusters.push(cluster);
        }
        clusters.append(&mut alone);
        self.regions.clusters = clusters;
    }

    fn start<'a>(&'a self, windows: &'a [Window]) -> &'a [Window] {
        if self.regions.start.is_empty() { windows } else { &self.regions.start }
    }

    pub fn ask(&mut self, windows: &[Window], origin: (f64, f64), mut ask: impl FnMut(usize, f64, f64)) -> bool {
        if self.settling() {
            self.cluster();
            for cluster in &self.regions.clusters {
                beneath(cluster.rect, self.start(windows), windows, origin, |_, hit| {
                    if let Some((index, x, y)) = hit {
                        ask(index, x, y);
                    }
                });
            }
            return true;
        }
        for region in &self.regions.list {
            let Place::At { offset, front, .. } = place(region, windows) else { continue };
            covering(shifted(region.rect, offset), &windows[..front], origin, |index, shared| {
                let (x, y) = middle(shifted(shared, origin));
                ask(index, x, y);
            });
        }
        false
    }

    pub fn track(&mut self, windows: &[Window], origin: (f64, f64), mut hit: impl FnMut() -> bool) -> bool {
        let (mut redraw, mut gone) = (false, Vec::new());
        for index in 0..self.regions.list.len() {
            let mut covers = std::mem::take(&mut self.regions.scratch);
            covers.clear();
            let region = &self.regions.list[index];
            let before = region.placed();
            let (offset, owner, hidden) = match place(region, windows) {
                Place::Missing => (region.offset, region.owner, true),
                Place::Resized => {
                    let region = &mut self.regions.list[index];
                    gone.extend(region.members.drain(..).map(|member| member.key));
                    self.regions.scratch = covers;
                    continue;
                }
                Place::At { offset, front, window } => {
                    covering(shifted(region.rect, offset), &windows[..front], origin, |_, shared| {
                        if hit() {
                            covers.push(shared);
                        }
                    });
                    (offset, window, false)
                }
            };
            let region = &mut self.regions.list[index];
            let changed = region.offset != offset || region.hidden != hidden || region.covers != covers;
            (region.offset, region.owner, region.hidden) = (offset, owner, hidden);
            std::mem::swap(&mut region.covers, &mut covers);
            self.regions.scratch = covers;
            if changed {
                let area = union(before, region.placed());
                self.regions.moved = Some(self.regions.moved.map_or(area, |moved| union(moved, area)));
                redraw = true;
            }
        }
        if gone.is_empty() {
            return redraw;
        }
        self.regions.list.retain(|region| !region.members.is_empty());
        gone.retain(|key| !self.regions.holds(*key));
        self.drop_marks(&gone);
        true
    }

    fn drop_marks(&mut self, keys: &[u64]) {
        let dropped = self.remove(|mark| keys.contains(&mark.key));
        self.regions.dropped.extend(dropped);
        self.regions.changed = true;
        self.stale[1] = Stale::Rebuild;
    }

    fn times(&self, cluster: &Cluster) -> Option<(f64, f64)> {
        let held = |key: u64| {
            cluster.marks.contains(&key) || cluster.regions.iter().any(|index| self.regions.list[*index].holds(key))
        };
        let times = self.marks.iter().filter(|mark| !mark.erases && held(mark.key)).filter_map(|mark| mark.times);
        times.reduce(|a, b| (a.0.min(b.0), a.1.max(b.1)))
    }

    pub fn settle(&mut self, windows: &[Window], origin: (f64, f64), now: f64, mut hit: impl FnMut() -> bool) {
        let area = self.area();
        for mark in self.marks.iter_mut().filter(|mark| mark.ink) {
            mark.times.get_or_insert((now, now));
        }
        let mut clusters = std::mem::take(&mut self.regions.clusters);
        for cluster in &mut clusters {
            let mut owner = None;
            beneath(cluster.rect, self.start(windows), windows, origin, |window, asked| {
                if (asked.is_none() || hit()) && owner.is_none() {
                    owner = Some(window);
                }
            });
            (cluster.owner, cluster.times) = (owner, self.times(cluster));
        }
        gather(&mut clusters, self.start(windows), origin);
        let kept: Vec<bool> = self.regions.list.iter().map(|region| region.apart(area)).collect();
        let mut old: Vec<Option<Region>> = std::mem::take(&mut self.regions.list).into_iter().map(Some).collect();
        let mut fresh = Vec::new();
        for cluster in clusters {
            let owner = cluster.owner;
            let earliest = |region: &Region| region.members.first().map(|member| member.key);
            let mut regions: Vec<(usize, Region)> =
                cluster.regions.iter().filter_map(|index| Some((*index, old[*index].take()?))).collect();
            let grouped =
                regions.iter().filter_map(|(_, region)| earliest(region)).chain(cluster.marks.iter().copied());
            let first = grouped.min().unwrap_or_default();
            let attached = |region: &Region| region.attached.filter(|window| owner.is_some_and(|o| o.id == window.id));
            let known = regions.iter().find_map(|(_, region)| attached(region)).or(owner);
            for (_, region) in &mut regions {
                region.attached = attached(region).or(owner);
                region.owner = owner;
            }
            if !cluster.marks.is_empty() {
                let (merged, moved): (Vec<_>, Vec<_>) = regions.into_iter().partition(|(_, region)| region.unmoved());
                regions = moved;
                let mut members: Vec<Member> = Vec::new();
                let mut rect: Option<Rect> = None;
                for mark in self.marks.iter().filter(|mark| cluster.marks.contains(&mark.key)) {
                    members.push(Member { key: mark.key, dx: mark.offset.0, dy: mark.offset.1 });
                    let bounds = mark.bounds().map(|bounds| shifted(bounds, mark.offset));
                    rect = rect.map_or(bounds, |all| bounds.map(|bounds| union(all, bounds)));
                }
                let mut rect = rect.and_then(|rect| pixels(rect, area));
                let mut cuts = Vec::new();
                for (_, region) in &merged {
                    members.extend(&region.members);
                    cuts.extend(&region.cuts);
                    rect = Some(rect.map_or(region.rect, |all| union(all, region.rect)));
                }
                members.sort_by_key(|member| member.key);
                members.dedup_by_key(|member| member.key);
                regions.push((
                    usize::MAX,
                    Region {
                        id: self.regions.next(),
                        members,
                        cuts,
                        rect: rect.unwrap_or_default(),
                        offset: (0.0, 0.0),
                        covers: Vec::new(),
                        hidden: false,
                        owner,
                        attached: known,
                    },
                ));
            }
            fresh.extend(regions.into_iter().map(|(index, region)| {
                let order =
                    if kept.get(index) == Some(&true) { (false, index as u64, 0) } else { (true, first, index) };
                (order, region)
            }));
        }
        let rest = old.into_iter().enumerate();
        fresh.extend(rest.filter_map(|(index, region)| Some(((false, index as u64, 0), region?))));
        fresh.sort_by_key(|(order, _)| *order);
        let mut fresh: Vec<Region> = fresh.into_iter().map(|(_, region)| region).collect();
        self.erase(&mut fresh);
        self.regions.list = fresh;
        self.regions.settled = self.marks.iter().map(|mark| mark.key).max().unwrap_or_default();
        self.regions.start.clear();
        let idle = self.marks.iter().filter(|mark| mark.erases && !self.regions.holds(mark.key));
        let idle: Vec<u64> = idle.map(|mark| mark.key).collect();
        self.drop_marks(&idle);
    }

    fn erase(&mut self, regions: &mut [Region]) {
        for eraser in self.marks.iter().filter(|mark| mark.erases && mark.key > self.regions.settled) {
            let Some(bounds) = eraser.bounds().map(|bounds| shifted(bounds, eraser.offset)) else { continue };
            let (ex, ey) = eraser.offset;
            for region in regions.iter_mut().filter(|region| !region.buried()) {
                let earlier = region.members.iter().any(|member| member.key < eraser.key);
                let (dx, dy) = (region.offset.0 - ex, region.offset.1 - ey);
                let meets = |member: &Member| {
                    let mark = self.marks.iter().find(|mark| mark.key == member.key && !mark.erases);
                    mark.is_some_and(|mark| touches(eraser, mark, (member.dx + dx, member.dy + dy), &region.covers))
                };
                let exposed = || region.covers.is_empty() || region.members.iter().any(meets);
                if earlier && intersection(region.placed(), bounds).is_some() && exposed() {
                    self.regions.serial += 1;
                    region.id = self.regions.serial;
                    region.members.push(Member { key: eraser.key, dx: 0.0 - dx, dy: 0.0 - dy });
                    region
                        .cuts
                        .extend(region.covers.iter().map(|cover| (eraser.key, shifted(*cover, (-region.offset.0, -region.offset.1)))));
                    region.members.sort_by_key(|member| member.key);
                }
            }
        }
    }

    pub fn erase_region(&mut self, id: u64) -> bool {
        let Some(index) = self.regions.list.iter().position(|region| region.id == id) else { return false };
        let region = self.regions.list.remove(index);
        let gone: Vec<u64> =
            region.members.iter().map(|member| member.key).filter(|key| !self.regions.holds(*key)).collect();
        self.drop_marks(&gone);
        true
    }

    pub fn forget(&mut self, removed: &[u64]) {
        let mut regions = std::mem::take(&mut self.regions);
        for region in &mut regions.list {
            let before = region.members.len();
            region.members.retain(|member| !removed.contains(&member.key));
            if region.members.len() != before {
                regions.serial += 1;
                region.id = regions.serial;
                regions.changed = true;
                self.stale[1] = Stale::Rebuild;
            }
        }
        let drawn = |key: u64| self.marks.iter().any(|mark| mark.key == key && !mark.erases);
        regions.list.retain(|region| region.members.iter().any(|member| drawn(member.key)));
        self.regions = regions;
    }
}

fn pixels(rect: Rect, area: Rect) -> Option<Rect> {
    let (left, top) = ((rect.x - MARGIN).floor(), (rect.y - MARGIN).floor());
    let (right, bottom) = ((rect.max_x() + MARGIN).ceil(), (rect.max_y() + MARGIN).ceil());
    intersection(Rect::new(left, top, right - left, bottom - top), area)
}

#[derive(Debug, Default)]
pub(super) struct Watch {
    pub windows: Vec<Window>,
    previous: Vec<Window>,
    next: f64,
    fast_until: f64,
    settling: bool,
    now: f64,
}

impl Watch {
    pub fn read(&mut self, windows: impl Iterator<Item = Window>, now: f64, frame: f64) {
        std::mem::swap(&mut self.previous, &mut self.windows);
        self.windows.clear();
        self.windows.extend(windows);
        if self.windows != self.previous {
            self.fast_until = now + FAST_FOR;
        }
        self.now = now;
        self.next = now + if now < self.fast_until { frame.clamp(0.001, SLOW) } else { SLOW };
    }

    pub fn ask(&mut self, surface: &mut Surface, origin: (f64, f64), ask: impl FnMut(usize, f64, f64)) {
        self.settling = surface.ask(&self.windows, origin, ask);
    }

    pub fn answer(&mut self, surface: &mut Surface, origin: (f64, f64), hit: impl FnMut() -> bool) -> bool {
        if std::mem::take(&mut self.settling) {
            surface.settle(&self.windows, origin, self.now, hit);
            self.next = 0.0;
            return true;
        }
        surface.track(&self.windows, origin, hit)
    }

    pub fn soon(&mut self) {
        self.next = 0.0;
    }

    pub fn wait(&self, surface: &Surface, now: f64, starting: bool) -> Option<f64> {
        if surface.busy() {
            return None;
        }
        if starting || surface.live() {
            return Some(0.0);
        }
        (!surface.regions.list.is_empty()).then(|| (self.next - now).max(0.0))
    }
}
