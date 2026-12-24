use std::iter::once;

use serde_json::{Value, json};

use super::board::{Mark, Surface};
use super::windows::{Region, encloses, grown, intersection, middle, shifted, union};
use crate::composer_motion::{Fold, FoldSpring, ease_out, spring};
use crate::inspection::geometry::Rect;

pub const NOT_PLAIN: &str = "Use a plain left click to dismiss an annotation.";
pub const CHANGED: &str = "Annotation changed. Check a fresh picture before clicking.";
pub const DISMISSED: &str = "\nDismissed annotation.";

const SIDE: f64 = 20.0;
const RIM: f64 = 1.0;
const PRESS_RIM: f64 = 11.0;
const EDGE: f64 = 22.0;
const APPROACH: f64 = 18.0;
const CORRIDOR: f64 = 14.0;
const PLATTER_RIM: f64 = 3.0;
const DRAG_START: f64 = 3.0;
const GRID: f64 = 48.0;
const CORNER_INSET: f64 = 0.292_893_218_813_452_4;
const QUICK: f64 = 1.0 / 60.0;
const QUIET: f64 = 0.064;
const NEAR: f64 = 200.0;
const APPEAR: FoldSpring = FoldSpring { response: 0.2, damping_fraction: 0.88, blend_duration: 0.0 };
const LEAVE: f64 = 0.14;
const LEFT: f64 = 0.8;

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Fade {
    pub opacity: f64,
    pub scale: f64,
    pub settled: bool,
}

pub fn fade(from: f64, shown: bool, still: bool, elapsed: f64) -> Fade {
    if shown {
        let sample = spring(APPEAR, Fold { from, to: 1.0, velocity: 0.0 }, elapsed);
        return Fade { opacity: sample.progress.clamp(0.0, 1.0), scale: 1.0, settled: sample.settled };
    }
    let p = ease_out(elapsed / LEAVE);
    let scale = if still { 1.0 } else { 1.0 + (LEFT - 1.0) * p };
    Fade { opacity: from * (1.0 - p), scale, settled: elapsed >= LEAVE }
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Pointer {
    pub x: f64,
    pub y: f64,
    pub scale: f64,
    pub now: f64,
    pub visible: Rect,
    pub pressed: bool,
    pub modified: bool,
    pub concealed: bool,
}

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Closer {
    pub probe: u64,
    pub panel: Rect,
    pub button: Rect,
    pub wait: f64,
    pub columns: u32,
    pub rows: u32,
    pub kind: u32,
    pub visible: bool,
    pub accepts: bool,
    pub animated: bool,
    pub grabs: bool,
}

impl Closer {
    pub const DRAWING: u32 = 1;
    pub const WINDOW: u32 = 2;
    pub const PLATTER: u32 = 3;

    pub fn json(&self) -> Value {
        let rect = |rect: Rect| json!([rect.x, rect.y, rect.width, rect.height]);
        let kind = ["none", "drawing", "window", "platter"][self.kind as usize];
        json!({"probe": (self.probe != 0).then_some(self.probe), "grid": [self.columns, self.rows],
               "panel": self.visible.then(|| rect(self.panel)), "button": self.visible.then(|| rect(self.button)),
               "kind": kind, "accepts": self.accepts, "animated": self.animated, "grabs": self.grabs,
               "wait": (self.wait >= 0.0).then_some(self.wait)})
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(super) enum Target {
    Region(u64),
    Platter(u64),
}

#[derive(Clone, Copy, Debug)]
struct Shown {
    target: Target,
    kind: u32,
    place: Rect,
    wanted: Rect,
    button: Rect,
    since: f64,
}

#[derive(Debug)]
struct Drag {
    keys: Vec<u64>,
    start: (f64, f64),
    moved: (f64, f64),
    moving: bool,
}

#[derive(Debug, PartialEq)]
pub(super) struct Moved {
    pub keys: Vec<u64>,
    pub by: (f64, f64),
    pub front: bool,
}

#[derive(Debug, Default)]
pub(super) struct Closing {
    pointer: Pointer,
    obstacles: Vec<Rect>,
    shown: Option<Shown>,
    hidden: Option<(Rect, f64)>,
    hidden_before: Option<f64>,
    probe: Option<u64>,
    held: bool,
    rearm: Option<Rect>,
    animated: bool,
    drag: Option<Drag>,
}

fn clamp_into(value: f64, low: f64, high: f64) -> f64 {
    value.max(low).min(high)
}

pub(super) fn anchor(place: Rect, area: Rect, covers: &[Rect], columns: usize, alpha: &[u8]) -> Option<(f64, f64)> {
    let visible = intersection(place, area)?;
    let rows = alpha.len().checked_div(columns)?;
    let (mut best, mut nearest) = (None, f64::INFINITY);
    for (index, _) in alpha.iter().take(columns * rows).enumerate().filter(|(_, alpha)| **alpha != 0) {
        let (column, row) = (index % columns, index / columns);
        let x = place.x + (column as f64 + 0.5) * place.width / columns as f64;
        let y = place.y + (row as f64 + 0.5) * place.height / rows as f64;
        if !visible.contains(x, y) || covers.iter().any(|cover| cover.contains(x, y)) {
            continue;
        }
        let (u, v) = ((x - visible.x) / visible.width, (y - visible.y) / visible.height);
        let distance = u * u + v * v;
        if distance < nearest {
            (best, nearest) = (Some((x, y)), distance);
        }
    }
    best
}

pub(super) fn button_at((x, y): (f64, f64), screen: Rect, scale: f64) -> Rect {
    let (half, edge) = (SIDE * scale / 2.0, EDGE * scale);
    let x = clamp_into(x - half, screen.x + edge, screen.max_x() - edge);
    let y = clamp_into(y - half, screen.y + edge, screen.max_y() - edge);
    Rect::new((x - half).floor(), (y - half).ceil(), 2.0 * half, 2.0 * half)
}

pub(super) fn avoid(frame: Rect, screen: Rect, obstacles: &[Rect]) -> Option<Rect> {
    let solid = |rect: &Rect| {
        let (left, top) = (rect.x.floor(), rect.y.floor());
        Rect::new(left, top, rect.max_x().ceil() - left, rect.max_y().ceil() - top)
    };
    let obstacles = || obstacles.iter().filter(|rect| rect.width > 0.0 && rect.height > 0.0).map(solid);
    let free = |frame: Rect| obstacles().all(|obstacle| intersection(obstacle, frame).is_none());
    if free(frame) {
        return Some(frame);
    }
    let across = || {
        once(clamp_into(frame.x, screen.x, screen.max_x() - frame.width))
            .chain(obstacles().flat_map(|obstacle| [obstacle.x - frame.width, obstacle.max_x()]))
    };
    let down = || {
        once(clamp_into(frame.y, screen.y, screen.max_y() - frame.height))
            .chain(obstacles().flat_map(|obstacle| [obstacle.max_y(), obstacle.y - frame.height]))
    };
    let (mut best, mut nearest) = (None, f64::INFINITY);
    for x in across() {
        for y in down() {
            let candidate = Rect::new(x, y, frame.width, frame.height);
            let distance = (x - frame.x).hypot(y - frame.y);
            if distance < nearest && encloses(screen, candidate) && free(candidate) {
                (best, nearest) = (Some(candidate), distance);
            }
        }
    }
    best
}

pub(super) fn platter_button(place: Rect, radius: f64, scale: f64) -> Rect {
    let (inset, half) = (CORNER_INSET * radius, SIDE * scale / 2.0);
    Rect::new(place.x + inset - half, place.y + inset - half, 2.0 * half, 2.0 * half)
}

fn within_rounded(rect: Rect, (rx, ry): (f64, f64), x: f64, y: f64) -> bool {
    if !rect.contains(x, y) {
        return false;
    }
    let dx = (rect.x + rx - x).max(x - (rect.max_x() - rx)).max(0.0);
    let dy = (rect.y + ry - y).max(y - (rect.max_y() - ry)).max(0.0);
    dx == 0.0 || dy == 0.0 || (dx / rx).powi(2) + (dy / ry).powi(2) <= 1.0
}

fn grid(place: Rect) -> (u32, u32) {
    (place.width.clamp(1.0, GRID) as u32, place.height.clamp(1.0, GRID) as u32)
}

fn numbers<const COUNT: usize>(mark: &Mark, key: &str) -> Option<[f64; COUNT]> {
    let values = mark.value.get(key)?.as_array().filter(|values| values.len() == COUNT)?;
    let mut numbers = [0.0; COUNT];
    for (number, value) in numbers.iter_mut().zip(values) {
        *number = value.as_f64()?;
    }
    Some(numbers)
}

fn platter(mark: &Mark) -> Option<(Rect, (f64, f64))> {
    if mark.ink || mark.value.get("shape").and_then(Value::as_str) != Some("roundedRect") {
        return None;
    }
    let [x, y, width, height] = numbers(mark, "rect")?;
    let [rx, ry] = numbers(mark, "corner")?;
    Some((Rect::new(x, y, width, height), (rx, ry)))
}

impl Surface {
    fn platter_at(&self, x: f64, y: f64) -> Option<(u64, Rect, (f64, f64))> {
        self.marks.iter().rev().find_map(|mark| {
            let (rect, corner) = platter(mark)?;
            within_rounded(rect, corner, x, y).then_some((mark.key, rect, corner))
        })
    }

    pub fn platter_group(&self, key: u64) -> Vec<u64> {
        let mut above = self.marks.iter().skip_while(|mark| mark.key != key);
        let Some((rect, _)) = above.next().and_then(platter) else { return Vec::new() };
        let mut keys = vec![key];
        for mark in above.filter(|mark| !mark.ink) {
            match mark.value.get("shape").and_then(Value::as_str) {
                Some("roundedRect") => break,
                Some("label") => {
                    let at = |index: usize| mark.value.get("at").and_then(|at| at.get(index)).and_then(Value::as_f64);
                    if at(0).zip(at(1)).is_some_and(|(x, y)| rect.contains(x, y)) {
                        keys.push(mark.key);
                    }
                }
                _ => {}
            }
        }
        keys
    }

    fn standing(&self, target: Target, origin: (f64, f64)) -> Option<Rect> {
        match target {
            Target::Region(id) => {
                let region = self.regions.list.iter().find(|region| region.id == id && !region.hidden)?;
                Some(shifted(region.placed(), origin))
            }
            Target::Platter(key) => {
                let mark = self.marks.iter().find(|mark| mark.key == key)?;
                Some(shifted(platter(mark)?.0, origin))
            }
        }
    }

    fn region_at(&self, (x, y): (f64, f64), scale: f64, current: Option<u64>) -> Option<&Region> {
        let mut candidate: Option<&Region> = None;
        for region in self.regions.list.iter().rev().filter(|region| !region.buried()) {
            let place = region.placed();
            let covered = region.covers.iter().any(|cover| cover.contains(x, y));
            if covered || !grown(place, APPROACH * scale).contains(x, y) {
                continue;
            }
            if place.contains(x, y) {
                return Some(region);
            }
            if candidate.is_none() || current == Some(region.id) {
                candidate = Some(region);
            }
        }
        candidate
    }
}

impl Closing {
    fn frame(button: Rect, scale: f64) -> Rect {
        grown(button, RIM * scale)
    }

    fn vacate(&mut self, button: Rect) {
        self.hidden_before = self.hidden.map(|(_, at)| at);
        self.hidden = Some((Self::frame(button, self.pointer.scale), self.pointer.now));
    }

    pub fn hide(&mut self, animated: bool) {
        if let Some(shown) = self.shown.take() {
            self.vacate(shown.button);
            self.animated = animated;
        }
        (self.held, self.rearm) = (false, None);
    }

    pub fn stop(&mut self) {
        self.hide(false);
        (self.drag, self.probe) = (None, None);
    }

    fn avoided(&self, wanted: Rect) -> Option<Rect> {
        let scale = self.pointer.scale;
        let frame = avoid(Self::frame(wanted, scale), self.pointer.visible, &self.obstacles)?;
        Some(grown(frame, -RIM * scale))
    }

    fn show(&mut self, target: Target, kind: u32, place: Rect, wanted: Rect) {
        let Some(button) = self.avoided(wanted) else { return };
        self.shown = Some(Shown { target, kind, place, wanted, button, since: self.pointer.now });
        self.animated = true;
    }

    fn revise(&mut self, surface: &Surface, origin: (f64, f64)) {
        let Some(mut shown) = self.shown else { return };
        let Some(place) = surface.standing(shown.target, origin) else { return self.hide(false) };
        if place != shown.place {
            if matches!(shown.target, Target::Region(_)) {
                return self.hide(false);
            }
            shown.wanted = shifted(shown.wanted, (place.x - shown.place.x, place.y - shown.place.y));
            shown.place = place;
        }
        if !self.held {
            let Some(button) = self.avoided(shown.wanted) else { return self.hide(false) };
            if button != shown.button {
                self.vacate(shown.button);
                (shown.button, shown.since) = (button, self.pointer.now);
            }
        }
        self.shown = Some(shown);
    }

    fn stays(&self) -> bool {
        let Some(shown) = self.shown else { return false };
        let (Pointer { x, y, scale, .. }, frame) = (self.pointer, Self::frame(shown.button, self.pointer.scale));
        if matches!(shown.target, Target::Platter(_)) {
            return grown(shown.button, PLATTER_RIM * scale).contains(x, y);
        }
        frame.contains(x, y)
    }

    fn bridged(&self) -> bool {
        let Some(shown) = self.shown.filter(|shown| matches!(shown.target, Target::Region(_))) else { return false };
        let (Pointer { x, y, scale, .. }, frame) = (self.pointer, Self::frame(shown.button, self.pointer.scale));
        let (cx, cy) = middle(frame);
        let foot = Rect::new(
            clamp_into(cx, shown.place.x, shown.place.max_x()),
            clamp_into(cy, shown.place.y, shown.place.max_y()),
            1.0,
            1.0,
        );
        grown(union(frame, foot), CORRIDOR * scale).contains(x, y)
    }

    pub fn hover(&mut self, surface: &Surface, origin: (f64, f64), pointer: Pointer, obstacles: &[Rect]) -> Closer {
        self.pointer = Pointer { scale: if pointer.scale > 0.0 { pointer.scale } else { 1.0 }, ..pointer };
        self.obstacles.clear();
        self.obstacles.extend_from_slice(obstacles);
        self.probe = None;
        if pointer.concealed || surface.busy() {
            self.hide(false);
            return self.closer(surface, origin);
        }
        self.revise(surface, origin);
        if self.rearm.is_some_and(|rearm| rearm.contains(pointer.x, pointer.y)) {
            self.rearm = None;
        }
        if self.held || self.drag.is_some() || self.stays() {
            return self.closer(surface, origin);
        }
        let local = (pointer.x - origin.0, pointer.y - origin.1);
        let current = self.shown.map(|shown| shown.target);
        let known = current.and_then(|target| if let Target::Region(id) = target { Some(id) } else { None });
        let region = surface.region_at(local, self.pointer.scale, known);
        let direct = region.is_some_and(|region| region.placed().contains(local.0, local.1));
        if !direct && self.bridged() {
            return self.closer(surface, origin);
        }
        let found = match region {
            Some(region) => Some(Target::Region(region.id)),
            None => surface.platter_at(local.0, local.1).map(|(key, ..)| Target::Platter(key)),
        };
        if found == current && found.is_some() {
            return self.closer(surface, origin);
        }
        self.hide(found.is_none());
        match found {
            Some(Target::Region(id)) if !pointer.pressed && !pointer.modified => self.probe = Some(id),
            Some(Target::Platter(key)) => {
                if let Some((_, rect, (rx, ry))) = surface.platter_at(local.0, local.1) {
                    let place = shifted(rect, origin);
                    let wanted = platter_button(place, rx.min(ry), self.pointer.scale);
                    self.show(Target::Platter(key), Closer::PLATTER, place, wanted);
                }
            }
            _ => {}
        }
        self.closer(surface, origin)
    }

    pub fn probed(&mut self, surface: &Surface, origin: (f64, f64), alpha: &[u8]) -> Closer {
        let probed = self.probe.take().and_then(|id| surface.regions.list.iter().find(|region| region.id == id));
        if let Some(region) = probed {
            let place = region.placed();
            let (columns, _) = grid(place);
            if let Some((x, y)) = anchor(place, surface.area(), &region.covers, columns as usize, alpha) {
                let wanted = button_at((x + origin.0, y + origin.1), self.pointer.visible, self.pointer.scale);
                let kind = if region.owned() { Closer::WINDOW } else { Closer::DRAWING };
                self.show(Target::Region(region.id), kind, shifted(place, origin), wanted);
            }
        }
        self.closer(surface, origin)
    }

    fn wait(&self, surface: &Surface, origin: (f64, f64)) -> Option<f64> {
        if self.shown.is_some() || self.drag.is_some() {
            return Some(QUICK);
        }
        let platters = surface.marks.iter().filter_map(platter).map(|(rect, _)| rect);
        let mut places = surface.regions.list.iter().map(Region::placed).chain(platters).peekable();
        places.peek()?;
        let (x, y) = (self.pointer.x - origin.0, self.pointer.y - origin.1);
        let near = places.any(|place| grown(place, NEAR * self.pointer.scale).contains(x, y));
        Some(if near { QUICK } else { QUIET })
    }

    fn closer(&self, surface: &Surface, origin: (f64, f64)) -> Closer {
        let (x, y) = (self.pointer.x - origin.0, self.pointer.y - origin.1);
        let grabs = !self.pointer.concealed && (self.drag.is_some() || surface.platter_at(x, y).is_some());
        let mut closer = Closer {
            wait: self.wait(surface, origin).unwrap_or(-1.0),
            animated: self.animated,
            grabs,
            ..Closer::default()
        };
        let probed = |id: u64| surface.regions.list.iter().find(|region| region.id == id);
        if let Some(region) = self.probe.and_then(probed) {
            closer.probe = region.id;
            (closer.columns, closer.rows) = grid(region.placed());
        }
        if let Some(shown) = self.shown {
            let scale = self.pointer.scale;
            let rim = if self.held { RIM + PRESS_RIM } else { RIM };
            closer.visible = true;
            closer.kind = shown.kind;
            closer.button = shown.button;
            closer.panel = grown(shown.button, rim * scale);
            closer.accepts = self.rearm.is_none();
        }
        closer
    }

    pub fn press(&mut self, phase: &str, x: f64, y: f64) -> Option<Option<Target>> {
        let Some(shown) = self.shown else { return Some(None) };
        let scale = self.pointer.scale;
        let frame = Self::frame(shown.button, scale);
        match phase {
            "began" => (self.held, self.rearm) = (true, None),
            "released" => {
                self.held = false;
                let near = grown(frame, PRESS_RIM * scale);
                self.rearm = (!frame.contains(x, y)).then(|| if near.contains(x, y) { frame } else { near });
            }
            "cancelled" => (self.held, self.rearm) = (false, None),
            "clicked" => {
                self.hide(false);
                return Some(Some(shown.target));
            }
            _ => return None,
        }
        Some(None)
    }

    pub fn dismiss(
        &mut self,
        plain: bool,
        captured: Option<f64>,
        x: f64,
        y: f64,
    ) -> Result<Option<Target>, &'static str> {
        let vacated =
            self.hidden.and_then(|(frame, at)| if frame.contains(x, y) { Some(at) } else { self.hidden_before });
        if vacated.is_some_and(|at| captured.is_none_or(|captured| at >= captured)) {
            return Err(CHANGED);
        }
        let scale = self.pointer.scale;
        if let Some(shown) = self.shown.filter(|shown| Self::frame(shown.button, scale).contains(x, y)) {
            if !plain {
                return Err(NOT_PLAIN);
            }
            if captured.is_none_or(|captured| shown.since > captured) {
                return Err(CHANGED);
            }
            self.hide(false);
            return Ok(Some(shown.target));
        }
        Ok(None)
    }

    pub fn drag(&mut self, surface: &Surface, phase: &str, x: f64, y: f64) -> Option<Option<Moved>> {
        if phase == "began" {
            self.drag = surface.platter_at(x, y).map(|(key, ..)| Drag {
                keys: surface.platter_group(key),
                start: (x, y),
                moved: (0.0, 0.0),
                moving: false,
            });
            return Some(None);
        }
        if !matches!(phase, "moved" | "ended" | "cancelled") {
            return None;
        }
        let Some(mut drag) = self.drag.take() else { return Some(None) };
        drag.keys.retain(|key| surface.marks.iter().any(|mark| mark.key == *key));
        if phase == "cancelled" || drag.keys.is_empty() {
            return Some(None);
        }
        let total = (x - drag.start.0, y - drag.start.1);
        let front = !drag.moving && total.0.hypot(total.1) >= DRAG_START * self.pointer.scale.max(f64::MIN_POSITIVE);
        drag.moving |= front;
        let by = (total.0 - drag.moved.0, total.1 - drag.moved.1);
        let moved = (drag.moving && (front || by != (0.0, 0.0))).then(|| Moved { keys: drag.keys.clone(), by, front });
        if moved.is_some() {
            drag.moved = total;
        }
        if phase == "moved" {
            self.drag = Some(drag);
        }
        Some(moved)
    }
}
