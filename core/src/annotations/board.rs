use std::collections::BTreeMap;
use std::sync::Arc;

use serde_json::{Map, Value, json};
use unicode_segmentation::UnicodeSegmentation;

use super::avoidance::{Avoidance, Composers};
use super::backing::Backing;
use super::closing::{self, Closer, Closing, Moved, Pointer, Target};
use super::cursor::Cursors;
use super::draft::{Draft, Drafting};
use super::layers::{Plan, Reach, Seen, Stale, along};
use super::pacing::{CHARACTERS_PER_SECOND, Pacing};
use super::selection::{Copy, Floating, Grab};
use super::stroke::{Lead, Stroke};
use super::tuning::{TOOLS, Tuning};
use super::windows::{Follow, Region, Regions, Watch, Window};
use super::writer::Writers;
use super::{Area, DARK_PLATTER, Unsupported, ink, mark};
use crate::commands::value::{integer, is_control, is_space, string};
use crate::inspection::geometry::Rect;

pub const DESKTOP_MARKS: usize = 1024;
pub const CANVAS_MARKS: usize = 256;
pub const INK_MARKS: usize = 4096;
pub const CANVAS_LIMIT: usize = 64;
pub const LIST_LIMIT: usize = 32;
pub const RETAINED_LIMIT: usize = 64;
pub const RETAINED_BYTES: u64 = 128 * 1024 * 1024;
pub const CLEARED: &str = "User cleared desktop shapes, labels and ink. Tools reset. Start with absolute coordinates.";
pub const PAUSED: &str = "Drawing paused. Ink is preserved. Restart tools with absolute coordinates.";

const DRAWING: [&str; 10] = [
    "computer.box",
    "computer.fill",
    "computer.rect",
    "computer.platter",
    "computer.line",
    "computer.circle",
    "computer.arc",
    "computer.polyline",
    "computer.label",
    "computer.ink",
];

/// Frame pixels and the display rectangle they cover (`[x, y, w, h]` in JSON).
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Frame {
    pub width: i64,
    pub height: i64,
    pub bounds: Rect,
    pub density: f64,
}

impl Frame {
    pub fn area(&self) -> Area {
        Area {
            width: self.width,
            height: self.height,
            bounds_width: self.bounds.width,
            bounds_height: self.bounds.height,
            density: self.density,
        }
    }

    fn valid(&self) -> bool {
        self.area().valid() && self.bounds.finite()
    }

    pub fn rect_json(&self) -> Value {
        json!([self.bounds.x, self.bounds.y, self.bounds.width, self.bounds.height])
    }
}

/// Why a command was refused.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Refusal {
    Unsupported,
    TooManyCanvases,
    Interrupted,
}

impl From<Unsupported> for Refusal {
    fn from(_: Unsupported) -> Self {
        Refusal::Unsupported
    }
}

/// What one request did: host effects in order, whether the canvas list
/// changed (`onCanvasesChanged`), and a `canvas.list` output.
#[derive(Debug, Default)]
pub struct Out {
    pub effects: Vec<Value>,
    pub changed: bool,
    pub output: Option<Value>,
    pub place: bool,
}

#[derive(Clone, Debug)]
pub(super) struct Mark {
    pub key: u64,
    pub id: Option<String>,
    pub image: u64,
    pub pasted: bool,
    pub bytes: u64,
    pub motion: Option<Motion>,
    pub ink: bool,
    pub width: f64,
    pub after: Option<u64>,
    pub reach: Reach,
    pub erases: bool,
    pub extent: Option<Rect>,
    pub seen: Seen,
    pub stroke: Option<Arc<Stroke>>,
    pub wet: bool,
    pub times: Option<(f64, f64)>,
    pub shift: (f64, f64),
    pub offset: (f64, f64),
    pub value: Map<String, Value>,
}

impl Mark {
    fn state(&self) -> Value {
        let mut value = self.value.clone();
        value.insert("motion".into(), json!(self.motion.map(|motion| motion.json(&self.value))));
        Value::Object(value)
    }
}

#[derive(Clone, Copy, Debug)]
pub(super) struct Motion {
    pub tool: &'static str,
    pub speed: f64,
    pub length: f64,
    pub drawn: f64,
    pub travel: f64,
    pub held: bool,
}

impl Motion {
    pub fn stroke(tool: &'static str, stroke: &Stroke, travel: f64) -> Self {
        Motion {
            tool,
            speed: stroke.speed,
            length: stroke.path.length,
            drawn: 0.0,
            travel,
            held: stroke.held && !stroke.marker,
        }
    }

    pub fn text(tool: &'static str, written: usize, characters: usize) -> Self {
        Motion {
            tool,
            speed: CHARACTERS_PER_SECOND,
            length: characters as f64,
            drawn: written as f64,
            travel: 0.0,
            held: false,
        }
    }

    fn json(&self, value: &Map<String, Value>) -> Value {
        json!({"length": self.reach(value, self.length), "drawn": self.reach(value, self.drawn)})
    }

    pub fn reach(&self, value: &Map<String, Value>, drawn: f64) -> f64 {
        match value.get("label").and_then(|label| label.get("text")).and_then(Value::as_str) {
            Some(text) => prefix(text, drawn as usize).encode_utf16().count() as f64,
            None => drawn,
        }
    }

    fn remaining(&self) -> f64 {
        self.travel + (self.length - self.drawn) / self.speed
    }

    pub fn shown(&self) -> f64 {
        if self.tool == ink::TEXT { (self.drawn + 1e-6).floor() } else { self.drawn }
    }
}

fn prefix(text: &str, characters: usize) -> &str {
    text.grapheme_indices(true).nth(characters).map_or(text, |(end, _)| &text[..end])
}

fn cut(mark: &mut Mark, drawn: f64) {
    if let Some(Value::String(text)) = mark.value.get_mut("label").and_then(|label| label.get_mut("text")) {
        *text = prefix(text, drawn as usize).to_owned();
        return;
    }
    let Reach::Along(points) = &mut mark.reach else { return };
    if let Some(stroke) = &mark.stroke {
        stroke.stop(drawn);
    }
    let mut visible = Vec::new();
    along(points, drawn, |x, y| visible.push((x, y)));
    mark.value.insert("points".into(), visible.iter().map(|(x, y)| json!([x, y])).collect());
    *points = visible.into();
}

const EXACT: f64 = 1e-6;

fn coordinates(value: &Map<String, Value>) -> Vec<f64> {
    fn numbers(value: &Value, into: &mut Vec<f64>) {
        match value {
            Value::Array(items) => items.iter().for_each(|item| numbers(item, into)),
            _ => into.extend(value.as_f64()),
        }
    }
    let mut found = Vec::new();
    ["rect", "center", "at", "points"].iter().filter_map(|key| value.get(*key)).for_each(|v| numbers(v, &mut found));
    found
}

fn kept_shift(mark: &Mark, value: &Map<String, Value>) -> (f64, f64) {
    let (dx, dy) = mark.shift;
    let mut moved = value.clone();
    translate(&mut moved, mark.shift);
    let (old, new) = (coordinates(&mark.value), coordinates(&moved));
    let same = mark.value.get("shape") == value.get("shape")
        && old.len() == new.len()
        && old.iter().zip(&new).all(|(a, b)| (a - b).abs() <= EXACT);
    if same { (dx, dy) } else { (0.0, 0.0) }
}

fn translate(value: &mut Map<String, Value>, (dx, dy): (f64, f64)) {
    if (dx, dy) == (0.0, 0.0) {
        return;
    }
    let shift = |point: &mut Value| {
        for (index, by) in [dx, dy].into_iter().enumerate() {
            if let Some(slot) = point.get_mut(index)
                && let Some(number) = slot.as_f64()
            {
                *slot = json!(number + by);
            }
        }
    };
    ["rect", "center", "at"].iter().for_each(|key| {
        value.get_mut(*key).into_iter().for_each(shift);
    });
    value.get_mut("points").and_then(Value::as_array_mut).into_iter().flatten().for_each(shift);
}

#[derive(Clone, Debug)]
pub(super) struct Pen {
    pub position: Option<(f64, f64)>,
    pub held: bool,
    pub color: Option<[f64; 4]>,
    pub size: Option<f64>,
    pub speed: f64,
    pub label: Option<u64>,
    pub tangent: Option<(f64, f64)>,
}

impl Default for Pen {
    fn default() -> Self {
        Pen { position: None, held: false, color: None, size: None, speed: 480.0, label: None, tangent: None }
    }
}

#[derive(Debug)]
pub(super) struct Surface {
    pub limit: usize,
    pub marks: Vec<Mark>,
    pub tools: BTreeMap<String, Pen>,
    pacing: [Option<Pacing>; TOOLS.len()],
    leads: [Option<Lead>; TOOLS.len()],
    pub backing: Backing,
    pub selection: Vec<(f64, f64)>,
    pub copy: Option<Copy>,
    pub floating: Option<Floating>,
    pub grab: Option<Grab>,
    pub stale: [Stale; 2],
    pub outlined: bool,
    pub regions: Regions,
    pub extent: (f64, f64),
    pub writers: Writers,
}

impl Surface {
    fn new(limit: usize) -> Self {
        Surface {
            limit,
            marks: Vec::new(),
            tools: BTreeMap::new(),
            pacing: Default::default(),
            leads: Default::default(),
            backing: Backing::Automatic,
            selection: Vec::new(),
            copy: None,
            floating: None,
            grab: None,
            stale: [Stale::Rebuild; 2],
            outlined: false,
            regions: Regions::default(),
            extent: (0.0, 0.0),
            writers: Writers::default(),
        }
    }

    pub fn remove(&mut self, mut gone: impl FnMut(&Mark) -> bool) -> Vec<u64> {
        let mut removed = Vec::new();
        self.marks.retain(|mark| {
            let gone = gone(mark);
            if gone {
                removed.push(mark.key);
                let stale = &mut self.stale[usize::from(mark.ink)];
                *stale = Stale::from(mark.seen).max(*stale);
            }
            !gone
        });
        self.unsettle_below(&removed);
        if !removed.is_empty() {
            self.forget(&removed);
        }
        removed
    }

    fn unsettle_below(&mut self, labels: &[u64]) {
        let mut below: Vec<u64> = Vec::new();
        loop {
            let found = below.len();
            for mark in &self.marks {
                let pushed = mark.after.is_some_and(|after| labels.contains(&after) || below.contains(&after));
                if pushed && !below.contains(&mark.key) {
                    below.push(mark.key);
                }
            }
            if below.len() == found {
                break;
            }
        }
        if !below.is_empty() {
            self.stale[1] = Stale::Rebuild;
            self.regions.renew(&below);
        }
    }

    /// Adds a mark: a mark with the same `id` is replaced, and the oldest
    /// one goes when the surface is full.
    pub fn append(&mut self, value: Map<String, Value>, motion: Option<Motion>, image: u64, cx: &mut Context) -> u64 {
        self.replace(None, value, motion, image, cx)
    }

    pub fn replace(
        &mut self,
        previous: Option<u64>,
        mut value: Map<String, Value>,
        motion: Option<Motion>,
        image: u64,
        cx: &mut Context,
    ) -> u64 {
        *cx.serial += 1;
        let key = *cx.serial;
        value.insert("key".into(), json!(key));
        value.entry("ink").or_insert(json!(false));
        value.entry("erases").or_insert(json!(false));
        let motion = motion.filter(|motion| motion.length > motion.drawn || motion.held || self.queued(motion.tool));
        if value.get("ink") == Some(&json!(true)) {
            value.insert("motion".into(), json!(motion.map(|motion| motion.json(&value))));
        }
        let id = value.get("id").and_then(Value::as_str).map(str::to_owned);
        let ink = value.get("ink") == Some(&json!(true));
        let known = |mark: &Mark| id.is_some() && mark.id == id && !mark.ink && !ink;
        let previous_shape = self.marks.iter().position(known);
        let shift = previous_shape.map_or((0.0, 0.0), |index| kept_shift(&self.marks[index], &value));
        translate(&mut value, shift);
        let next = previous_shape.map(|index| self.marks.get(index + 1).map(|mark| mark.key));
        let mut removed = self.remove(|mark| Some(mark.key) == previous || (id.is_some() && mark.id == id));
        let mut follow = Vec::new();
        for mark in &mut self.marks {
            if mark.after.is_none_or(|after| !removed.contains(&after)) {
                continue;
            }
            let (dx, dy) = self.regions.displacement(mark.key).unwrap_or(mark.offset);
            if ink::follows(&value, &mark.value, (-dx, -dy)) {
                mark.after = Some(key);
                mark.value.insert("after".into(), json!(key));
                follow.push(json!([mark.key, key]));
            }
        }
        if !ink
            && self.marks.iter().filter(|mark| !mark.ink).count() >= self.limit
            && let Some(oldest) = self.marks.iter().find(|mark| !mark.ink).map(|mark| mark.key)
        {
            removed.extend(self.remove(|mark| mark.key == oldest));
        }
        let place = next.map(|next| {
            next.and_then(|key| self.marks.iter().position(|mark| mark.key == key)).unwrap_or(self.marks.len())
        });
        let before = place.and_then(|index| self.marks.get(index)).map(|mark| mark.key);
        if before.is_some() {
            self.stale[0] = Stale::Rebuild;
        }
        let points = value.get("points").and_then(Value::as_array).map_or(1, Vec::len) as u64;
        let text =
            value.get("label").and_then(|label| label.get("text")).and_then(Value::as_str).map_or(0, str::len) as u64;
        let bytes = 256 + 16 * points + id.as_ref().map_or(0, |id| id.len() as u64) + text + image;
        cx.out.effects.push(json!({"op": "draw", "surface": cx.target, "remove": removed, "add": value,
                                   "follow": follow, "before": before}));
        value.remove("motion");
        let mark = Mark {
            key,
            id,
            image,
            pasted: false,
            bytes,
            motion,
            ink,
            width: value.get("width").and_then(Value::as_f64).unwrap_or_default(),
            after: value.get("after").and_then(Value::as_u64),
            reach: Reach::of(&value),
            erases: value.get("erases") == Some(&json!(true)),
            extent: None,
            seen: Seen::New,
            stroke: None,
            wet: false,
            times: None,
            shift,
            offset: (0.0, 0.0),
            value,
        };
        self.marks.insert(place.unwrap_or(self.marks.len()), mark);
        self.writers.expect(&self.marks);
        key
    }

    pub fn paint(&mut self, key: u64, mut stroke: Stroke) {
        let Some(mark) = self.marks.iter_mut().find(|mark| mark.key == key) else { return };
        stroke.seed = mark.key;
        if let Reach::Along(points) = &mut mark.reach {
            mark.bytes += 16 * stroke.path.points.len().saturating_sub(points.len()) as u64;
            *points = stroke.path.points.as_slice().into();
        }
        if mark.motion.is_none() {
            stroke.finish();
        }
        mark.stroke = Some(Arc::new(stroke));
    }

    pub fn lift(&mut self, tool: &str) {
        for motion in self.marks.iter_mut().filter_map(|mark| mark.motion.as_mut()) {
            motion.held &= motion.tool != tool;
        }
    }

    pub fn stroke(&self, key: u64) -> Option<Arc<Stroke>> {
        self.marks.iter().find(|mark| mark.key == key)?.stroke.clone()
    }

    pub(super) fn displace(&mut self, moved: &Moved) {
        for mark in self.marks.iter_mut().filter(|mark| moved.keys.contains(&mark.key)) {
            translate(&mut mark.value, moved.by);
            mark.reach = Reach::of(&mark.value);
            mark.shift = (mark.shift.0 + moved.by.0, mark.shift.1 + moved.by.1);
        }
        if moved.front {
            let (front, mut rest): (Vec<Mark>, Vec<Mark>) =
                std::mem::take(&mut self.marks).into_iter().partition(|mark| moved.keys.contains(&mark.key));
            rest.extend(front);
            self.marks = rest;
        }
        self.stale[0] = Stale::Rebuild;
    }

    pub fn full(&self) -> bool {
        let starts = |mark: &&Mark| mark.ink && mark.stroke.as_ref().is_none_or(|stroke| !stroke.continues);
        self.marks.iter().filter(starts).count() >= INK_MARKS
    }

    pub fn queued(&self, tool: &str) -> bool {
        self.marks.iter().any(|mark| mark.motion.is_some_and(|motion| motion.tool == tool))
    }

    pub fn play(&mut self, now: f64, mut report: impl FnMut(u64, f64, f64) -> bool) -> bool {
        if !self.write(now, &mut report) {
            return true;
        }
        for (slot, tool) in TOOLS.into_iter().enumerate().filter(|(_, tool)| *tool != ink::TEXT) {
            let backlog: f64 = self
                .marks
                .iter()
                .filter_map(|mark| mark.motion.filter(|motion| motion.tool == tool))
                .map(|motion| motion.remaining())
                .sum();
            if !self.queued(tool) {
                continue;
            }
            let (seconds, rate) = self.pacing[slot].get_or_insert_default().step(now, backlog);
            if seconds <= 0.0 {
                continue;
            }
            let mut budget = seconds * rate;
            let last = self.marks.iter().rfind(|mark| mark.motion.is_some_and(|motion| motion.tool == tool));
            let last = last.map(|mark| mark.key);
            for mark in &mut self.marks {
                let Some(motion) = mark.motion.as_mut().filter(|motion| motion.tool == tool) else { continue };
                let needed = motion.remaining();
                let reached = needed <= budget;
                let resting = reached
                    && Some(mark.key) == last
                    && mark.stroke.as_ref().is_some_and(|stroke| motion.held && stroke.pooling());
                let done = reached && !resting;
                mark.times = Some((mark.times.map_or(now, |(start, _)| start), now));
                let (before, was_shown) = (*motion, motion.shown());
                let spent = if resting { budget } else { needed.min(budget) };
                let travelled = spent.min(motion.travel);
                motion.travel -= travelled;
                motion.drawn = if reached { motion.length } else { motion.drawn + (spent - travelled) * motion.speed };
                let shown = motion.shown();
                if (done || shown > was_shown)
                    && !report(mark.key, motion.reach(&mark.value, shown), motion.reach(&mark.value, motion.length))
                {
                    *motion = before;
                    return true;
                }
                if let Some(stroke) = &mark.stroke
                    && (spent > travelled || done)
                {
                    stroke.play(motion.drawn, (spent - travelled) / rate, || self.leads[slot].take());
                    mark.wet = true;
                }
                if !done {
                    break;
                }
                budget -= needed;
                mark.motion = None;
                if let Some(stroke) = &mark.stroke {
                    stroke.finish();
                    if stroke.held {
                        self.leads[slot] = Some(stroke.end());
                    }
                }
            }
            if !self.queued(tool) {
                self.pacing[slot] = None;
            }
        }
        self.marks.iter().any(|mark| mark.motion.is_some())
    }

    fn release(&mut self) {
        self.tools.clear();
        self.pacing = Default::default();
        self.leads = Default::default();
        self.writers.clear();
        self.backing = Backing::Automatic;
        self.outlined |= !self.selection.is_empty();
        self.selection.clear();
        (self.copy, self.floating, self.grab) = (None, None, None);
    }

    fn pause(&mut self, target: Value, out: &mut Out) -> bool {
        let removed = self.remove(|mark| {
            let started = mark.stroke.as_ref().is_some_and(|stroke| stroke.started());
            !started && mark.motion.is_some_and(|motion| motion.shown() <= 0.0)
        });
        let (mut stopped, mut keys) = (Vec::new(), Vec::new());
        for mark in &mut self.marks {
            let Some(motion) = mark.motion.take() else { continue };
            if motion.drawn >= motion.length {
                mark.stroke.iter().for_each(|stroke| stroke.finish());
                continue;
            }
            stopped.push(json!([mark.key, motion.reach(&mark.value, motion.shown())]));
            keys.push(mark.key);
            cut(mark, motion.shown());
        }
        self.unsettle_below(&keys);
        let changed = !removed.is_empty() || !stopped.is_empty();
        self.release();
        out.effects.push(json!({"op": "interrupt", "surface": target, "remove": removed, "stop": stopped}));
        changed
    }

    fn rescale(&mut self, from: Frame, to: Frame) {
        let (sx, sy) = (to.width as f64 / from.width as f64, to.height as f64 / from.height as f64);
        for pen in self.tools.values_mut() {
            pen.position = pen.position.map(|(x, y)| {
                (ink::inside(x * sx, to.width), ink::inside(y * sy, to.height))
            });
            pen.size = pen.size.map(|size| size * sx);
            pen.speed *= sx;
        }
    }

    fn bytes(&self) -> u64 {
        self.marks.iter().map(|mark| mark.bytes).sum()
    }

    fn interrupt(&mut self, target: Value, out: &mut Out) {
        for mark in &mut self.marks {
            if mark.motion.take().is_some() {
                mark.stroke.iter().for_each(|stroke| stroke.finish());
            }
        }
        self.release();
        out.effects.push(json!({"op": "interrupt", "surface": target, "remove": [], "stop": []}));
    }

    fn state(&self) -> Value {
        let tools: Map<String, Value> = self
            .tools
            .iter()
            .map(|(name, pen)| {
                let position = pen.position.map(|(x, y)| json!([x, y]));
                let pen = json!({"position": position, "held": pen.held, "color": pen.color, "size": pen.size,
                                 "speed": pen.speed, "label": pen.label});
                (name.clone(), pen)
            })
            .collect();
        let copy = self.copy.as_ref().map(|copy| {
            json!({"copy": copy.key, "rect": [copy.rect.x, copy.rect.y, copy.rect.width, copy.rect.height], "bytes": copy.bytes})
        });
        json!({
            "marks": self.marks.iter().map(Mark::state).collect::<Vec<_>>(),
            "tools": tools,
            "background": match self.backing {
                Backing::Off => Value::Null,
                Backing::Automatic => json!("automatic"),
                Backing::Given(fill) => json!(fill),
            },
            "selection": self.selection.iter().map(|(x, y)| json!([x, y])).collect::<Vec<_>>(),
            "copy": copy,
            "bytes": self.bytes(),
        })
    }
}

impl Default for Surface {
    fn default() -> Self {
        Surface::new(DESKTOP_MARKS)
    }
}

#[derive(Clone, Copy, Debug)]
pub struct Palette {
    pub accent: [f64; 4],
    pub text: [f64; 4],
    pub window: [f64; 4],
}

impl Default for Palette {
    fn default() -> Self {
        Palette {
            accent: [0.0, 122.0 / 255.0, 1.0, 1.0],
            text: [0.0, 0.0, 0.0, 1.0],
            window: [236.0 / 255.0, 236.0 / 255.0, 236.0 / 255.0, 1.0],
        }
    }
}

/// What a drawing call needs besides its surface.
pub(super) struct Context<'a> {
    pub serial: &'a mut u64,
    pub target: Value,
    pub palette: Palette,
    pub tuning: &'a Tuning,
    pub out: &'a mut Out,
}

#[derive(Debug)]
struct Canvas {
    key: u64,
    id: String,
    title: String,
    frame: Frame,
    open: bool,
    closed_at: u64,
    surface: Surface,
}

impl Canvas {
    fn item(&self, retained: bool) -> Value {
        json!({"canvas": self.key, "id": self.id, "title": self.title, "open": self.open, "retained": retained,
               "bytes": self.surface.bytes()})
    }

    fn rect(&self) -> Value {
        self.frame.rect_json()
    }

    fn close(&mut self, order: &mut u64, out: &mut Out) -> bool {
        if !self.open {
            return false;
        }
        self.open = false;
        *order += 1;
        self.closed_at = *order;
        out.effects.push(json!({"op": "close", "canvas": self.key}));
        true
    }

    fn show(&mut self, moved: bool, out: &mut Out) -> bool {
        let was_open = self.open;
        self.open = true;
        out.effects.push(json!({"op": "show", "canvas": self.key, "title": self.title, "rect": self.rect(),
                                "moved": moved}));
        !was_open
    }

    fn discard(mut self, out: &mut Out) {
        self.surface.interrupt(json!(self.key), &mut Out::default());
        out.effects.push(json!({"op": "discard", "canvas": self.key}));
    }
}

/// A `computer.canvas` placement (`RealtimeCanvas.Placement`).
fn placement(fields: &Map<String, Value>, screen: Frame) -> Result<(String, String, Frame), Unsupported> {
    let pair = |key: &str| -> Result<(i64, i64), Unsupported> {
        let values = fields.get(key).and_then(Value::as_array).filter(|pair| pair.len() == 2).ok_or(Unsupported)?;
        Ok((integer(values.first()).ok_or(Unsupported)?, integer(values.get(1)).ok_or(Unsupported)?))
    };
    let name = string(fields.get("canvas_id"))
        .filter(|name| (1..=128).contains(&name.len()) && !name.chars().any(|c| is_space(c) || is_control(c)))
        .ok_or(Unsupported)?;
    let title = match fields.get("title") {
        None | Some(Value::Null) => name,
        Some(Value::String(title)) => title,
        Some(_) => return Err(Unsupported),
    };
    let newline = |c: char| matches!(c, '\n' | '\r' | '\u{0B}' | '\u{0C}' | '\u{85}' | '\u{2028}' | '\u{2029}');
    if title.len() > 512 || title.chars().any(|c| is_control(c) || newline(c)) {
        return Err(Unsupported);
    }
    let (left, top) = pair("origin")?;
    let (width, height) = pair("size")?;
    let fits = left >= 0
        && top >= 0
        && left < screen.width
        && top < screen.height
        && width > 0
        && height > 0
        && width <= screen.width - left
        && height <= screen.height - top;
    if !fits || !screen.valid() {
        return Err(Unsupported);
    }
    let (sx, sy) = screen.area().scale();
    let rect = Rect {
        x: screen.bounds.x + left as f64 * sx,
        y: screen.bounds.y + top as f64 * sy,
        width: width as f64 * sx,
        height: height as f64 * sy,
    };
    if !(1.0..=8192.0).contains(&rect.width) || !(1.0..=8192.0).contains(&rect.height) {
        return Err(Unsupported);
    }
    let title = if title.is_empty() { name } else { title };
    Ok((name.to_owned(), title.to_owned(), Frame { width, height, bounds: rect, density: screen.density }))
}

#[derive(Debug, Default)]
pub struct Board {
    serial: u64,
    order: u64,
    desktop: Surface,
    desktop_frame: Option<Frame>,
    drafting: Drafting,
    others: Vec<(Frame, Surface)>,
    watch: Watch,
    tuning: Tuning,
    closing: Closing,
    active: BTreeMap<String, Canvas>,
    retained: Vec<Canvas>,
    listing: Option<(String, Value)>,
    cleared: bool,
    retooled: Vec<String>,
    places: BTreeMap<String, Rect>,
    desktop_paused: bool,
    canvas_paused: bool,
    reduced: bool,
    avoidance: Avoidance,
}

impl Board {
    pub fn configure(
        &mut self,
        speed: Option<f64>,
        smoothing: Option<f64>,
        tools: Option<&[&str]>,
        session: bool,
    ) -> &Tuning {
        self.tuning.set(speed, smoothing);
        if tools.is_some_and(|tools| self.tuning.enable(tools)) {
            if session {
                self.retooled.push(self.tuning.note());
            } else {
                self.retooled.clear();
            }
        }
        &self.tuning
    }

    pub fn stroke(&mut self, surface: Option<u64>, key: u64) -> Option<Arc<Stroke>> {
        self.surface(surface)?.0.stroke(key)
    }

    pub fn perform(&mut self, command: &Value, frame: Frame, palette: Palette, out: &mut Out) -> Result<bool, Refusal> {
        let kind = string(command.get("type")).unwrap_or_default();
        let empty = Map::new();
        let fields = command.get("fields").and_then(Value::as_object).unwrap_or(&empty);
        match kind {
            "computer.annotations.clear" => {
                if fields.keys().any(|key| key != "type") {
                    return Err(Refusal::Unsupported);
                }
                self.clear(out);
                return Ok(true);
            }
            "computer.canvas.list" => {
                self.listing = None;
                if self.active.len() > LIST_LIMIT {
                    return Err(Refusal::TooManyCanvases);
                }
                let entries: Vec<Value> = self
                    .active
                    .values()
                    .map(
                        |canvas| json!({"canvas_id": canvas.id, "status": if canvas.open { "open" } else { "closed" }}),
                    )
                    .collect();
                let output = json!({"canvases": entries});
                let id = string(command.get("id")).unwrap_or_default().to_owned();
                self.listing = Some((id, output.clone()));
                out.output = Some(output);
                return Ok(true);
            }
            "computer.canvas" => {
                self.place(fields, frame, out)?;
                return Ok(true);
            }
            _ if !DRAWING.contains(&kind) => return Ok(false),
            "computer.ink" if string(fields.get("tool")).is_some_and(|tool| self.tuning.lacks(tool)) => {
                return Err(Refusal::Unsupported);
            }
            _ => {}
        }
        let canvas = fields.get("canvas_id").filter(|value| !value.is_null());
        let draft = match kind {
            "computer.ink" => self.settle_draft(command.get("id"), canvas.is_some(), frame, out)?,
            _ => None,
        };
        if let Some(target) = canvas {
            let canvas = target
                .as_str()
                .and_then(|id| self.active.get_mut(id))
                .filter(|canvas| canvas.open)
                .ok_or(Refusal::Unsupported)?;
            let area = canvas.frame.area();
            let mut cx =
                Context { serial: &mut self.serial, target: json!(canvas.key), palette, tuning: &self.tuning, out };
            return match draw(kind, fields, area, (0.0, 0.0), &mut canvas.surface, &mut cx)? {
                true => Ok(true),
                false => Err(Refusal::Unsupported),
            };
        }
        if kind != "computer.ink"
            && let Some(key) = string(fields.get("drawing_id")).map(|id| self.owner(id)).transpose()?.flatten()
        {
            let canvas = self.active.values_mut().find(|canvas| canvas.key == key).ok_or(Refusal::Unsupported)?;
            let (from, to) = (frame.bounds, canvas.frame.bounds);
            let mut cx = Context { serial: &mut self.serial, target: json!(key), palette, tuning: &self.tuning, out };
            let shift = (from.x - to.x, from.y - to.y);
            return Ok(draw(kind, fields, frame.area(), shift, &mut canvas.surface, &mut cx)?);
        }
        self.aim(frame, out);
        let area = frame.area();
        let mut cx = Context { serial: &mut self.serial, target: Value::Null, palette, tuning: &self.tuning, out };
        let Some(mut draft) = draft else { return Ok(draw(kind, fields, area, (0.0, 0.0), &mut self.desktop, &mut cx)?) };
        let finished = draft.finish(fields, area, &mut self.desktop, &mut cx);
        if finished.is_err() {
            self.desktop.pause(Value::Null, out);
        }
        Ok(finished.map(|()| true)?)
    }

    fn owner(&self, id: &str) -> Result<Option<u64>, Refusal> {
        let holds = |surface: &Surface| surface.marks.iter().any(|mark| !mark.ink && mark.id.as_deref() == Some(id));
        let mut owners = self.active.values().filter(|canvas| holds(&canvas.surface));
        let Some(canvas) = owners.next() else { return Ok(None) };
        if owners.next().is_some() || holds(&self.desktop) || !canvas.open {
            return Err(Refusal::Unsupported);
        }
        Ok(Some(canvas.key))
    }

    fn settle_draft(
        &mut self,
        id: Option<&Value>,
        on_canvas: bool,
        frame: Frame,
        out: &mut Out,
    ) -> Result<Option<Draft>, Refusal> {
        let id = string(id);
        if id.is_some() && self.drafting.halted.as_deref() == id {
            self.drafting.halted = None;
            return Err(Refusal::Interrupted);
        }
        let Some(draft) = self.drafting.draft.take() else { return Ok(None) };
        if Some(draft.id.as_str()) != id {
            self.desktop.pause(Value::Null, out);
            return Ok(None);
        }
        if on_canvas || self.desktop_frame != Some(frame) {
            let removed = self.desktop.remove(|mark| draft.keys.contains(&mark.key));
            out.effects.push(json!({"op": "draw", "surface": Value::Null, "remove": removed}));
            self.desktop.interrupt(Value::Null, out);
            return Ok(None);
        }
        Ok(Some(draft))
    }

    pub fn preview(
        &mut self,
        id: Option<&str>,
        draft: Option<(&Map<String, Value>, Frame)>,
        palette: Palette,
        out: &mut Out,
    ) {
        if self.drafting.draft.as_ref().is_some_and(|draft| Some(draft.id.as_str()) != id) {
            self.drafting.draft = None;
            self.desktop.pause(Value::Null, out);
        }
        if self.drafting.halted.as_deref() != id {
            self.drafting.halted = None;
        }
        let (Some(id), Some((fields, frame))) = (id, draft) else { return };
        if self.drafting.halted.is_some() || string(fields.get("tool")).is_some_and(|tool| self.tuning.lacks(tool)) {
            return;
        }
        self.aim(frame, out);
        let mut draft = self.drafting.draft.take().unwrap_or_else(|| Draft::new(id));
        let mut cx = Context { serial: &mut self.serial, target: Value::Null, palette, tuning: &self.tuning, out };
        if draft.grow(fields, frame.area(), &mut self.desktop, &mut cx).is_ok() || draft.started {
            self.drafting.draft = Some(draft);
        }
    }

    fn aim(&mut self, frame: Frame, out: &mut Out) {
        self.select(frame.bounds, out);
        match self.desktop_frame {
            Some(previous) if previous != frame && frame.area().valid() => self.desktop.rescale(previous, frame),
            _ => {}
        }
        self.desktop_frame = Some(frame);
        self.desktop.extent = (frame.bounds.width, frame.bounds.height);
        self.desktop.begin(&self.watch.windows);
    }

    fn place(&mut self, fields: &Map<String, Value>, frame: Frame, out: &mut Out) -> Result<(), Refusal> {
        let (id, title, local) = placement(fields, frame)?;
        if !self.active.contains_key(&id) && self.active.len() >= CANVAS_LIMIT {
            return Err(Refusal::TooManyCanvases);
        }
        let reuse = self.active.get(&id).is_some_and(|previous| {
            let old = previous.frame;
            old.width == local.width
                && old.height == local.height
                && (old.bounds.width, old.bounds.height) == (local.bounds.width, local.bounds.height)
        });
        if reuse && let Some(previous) = self.active.get_mut(&id) {
            let moved = (previous.frame.bounds.x, previous.frame.bounds.y) != (local.bounds.x, local.bounds.y);
            if moved {
                previous.close(&mut self.order, out);
            }
            previous.frame = local;
            previous.title = title;
            previous.show(moved, out);
        } else {
            if let Some(previous) = self.active.remove(&id) {
                previous.discard(out);
            }
            self.serial += 1;
            self.order += 1;
            let canvas = Canvas {
                key: self.serial,
                id: id.clone(),
                title,
                frame: local,
                open: true,
                closed_at: self.order,
                surface: Surface::new(CANVAS_MARKS),
            };
            out.effects.push(json!({"op": "open", "canvas": canvas.key, "id": canvas.id, "title": canvas.title,
                                    "rect": canvas.rect(), "frame": [local.width, local.height]}));
            self.active.insert(id, canvas);
        }
        out.changed = true;
        Ok(())
    }

    fn find(&mut self, key: u64) -> Option<&mut Canvas> {
        self.active.values_mut().chain(self.retained.iter_mut()).find(|canvas| canvas.key == key)
    }

    pub fn show(&mut self, key: u64, out: &mut Out) {
        if let Some(canvas) = self.find(key) {
            out.changed = canvas.show(false, out);
        }
    }

    pub fn close(&mut self, key: u64, out: &mut Out) {
        let mut order = self.order;
        if let Some(canvas) = self.find(key) {
            out.changed = canvas.close(&mut order, out);
        }
        self.order = order;
    }

    pub fn remove(&mut self, key: u64, out: &mut Out) {
        let canvas = if let Some(id) = self.active.values().find(|canvas| canvas.key == key).map(|c| c.id.clone()) {
            self.listing = None;
            self.active.remove(&id)
        } else {
            let index = self.retained.iter().position(|canvas| canvas.key == key);
            index.map(|index| self.retained.remove(index))
        };
        if let Some(canvas) = canvas {
            canvas.discard(out);
            out.changed = true;
        }
    }

    pub fn select(&mut self, bounds: Rect, out: &mut Out) {
        if self.desktop_frame.is_some_and(|frame| frame.bounds == bounds) {
            return;
        }
        let known = self.others.iter().position(|(frame, _)| frame.bounds == bounds);
        if self.desktop_frame.is_none() && known.is_none() {
            return;
        }
        let next = known.map(|index| self.others.remove(index));
        self.closing.stop();
        self.drafting.draft = None;
        self.desktop.interrupt(Value::Null, out);
        let (frame, surface) = next.map_or((None, Surface::default()), |(frame, surface)| (Some(frame), surface));
        let previous = std::mem::replace(&mut self.desktop, surface);
        if let Some(frame) = std::mem::replace(&mut self.desktop_frame, frame)
            && !previous.marks.is_empty()
        {
            self.others.push((frame, previous));
        }
        self.watch.soon();
        out.effects.push(json!({"op": "display", "rect": [bounds.x, bounds.y, bounds.width, bounds.height]}));
    }

    fn forget(&mut self, mut gone: impl FnMut(Rect) -> bool, out: &mut Out) {
        self.others.retain(|(frame, _)| {
            let gone = gone(frame.bounds);
            if gone {
                out.effects.push(json!({"op": "forget", "rect": frame.rect_json()}));
            }
            !gone
        });
    }

    pub fn flush(&mut self, out: &mut Out) {
        out.place = self.desktop_frame.is_some() && self.avoidance.wanted(&self.desktop, self.closing.dragging());
        let regions = &mut self.desktop.regions;
        if !regions.dropped.is_empty() {
            let remove = std::mem::take(&mut regions.dropped);
            out.effects.push(json!({"op": "draw", "surface": Value::Null, "remove": remove}));
        }
        if std::mem::take(&mut regions.changed) {
            let list: Vec<Value> = regions.list.iter().map(Region::json).collect();
            let mut measure = std::mem::take(&mut regions.unmeasured);
            measure.retain(|key| regions.holds(*key));
            out.effects.push(json!({"op": "regions", "settled": regions.settled, "regions": list, "measure": measure}));
        }
    }

    pub fn watch(&self, now: f64, starting: bool) -> Option<f64> {
        self.watch.wait(&self.desktop, now, starting)
    }

    fn origin(&self) -> (f64, f64) {
        self.desktop_frame.map_or((0.0, 0.0), |frame| (frame.bounds.x, frame.bounds.y))
    }

    pub fn windows(
        &mut self,
        windows: impl Iterator<Item = Window>,
        now: f64,
        frame: f64,
        ask: impl FnMut(usize, f64, f64),
    ) {
        let origin = self.origin();
        self.watch.read(windows, now, frame);
        self.watch.ask(&mut self.desktop, origin, ask);
    }

    pub fn follow(&mut self, now: f64, hit: impl FnMut() -> bool) -> Follow {
        let origin = self.origin();
        let redraw = self.watch.answer(&mut self.desktop, origin, hit);
        Follow { redraw, regrouped: self.desktop.regions.changed, wait: self.watch(now, false) }
    }

    pub fn regions(&self) -> &[Region] {
        &self.desktop.regions.list
    }

    pub fn extent(&mut self, key: u64, extent: Rect) {
        if extent.finite() {
            self.desktop.measured(key, extent);
        }
    }

    pub fn hover(&mut self, pointer: Pointer, obstacles: &[Rect]) -> Closer {
        let origin = self.origin();
        self.closing.hover(&self.desktop, origin, pointer, obstacles)
    }

    pub fn probed(&mut self, alpha: &[u8]) -> Closer {
        let origin = self.origin();
        self.closing.probed(&self.desktop, origin, alpha)
    }

    fn erase(&mut self, target: Target, out: &mut Out) -> bool {
        match target {
            Target::Region(id) => self.desktop.erase_region(id),
            Target::Platter(key) => {
                let group = self.desktop.platter_group(key);
                let removed = self.desktop.remove(|mark| group.contains(&mark.key));
                if !removed.is_empty() {
                    out.effects.push(json!({"op": "draw", "surface": Value::Null, "remove": removed}));
                }
                !group.is_empty()
            }
        }
    }

    pub fn press(&mut self, phase: &str, x: f64, y: f64, out: &mut Out) -> Option<bool> {
        let clicked = self.closing.press(phase, x, y)?;
        Some(clicked.is_some_and(|target| self.erase(target, out)))
    }

    pub fn dismiss(&mut self, plain: bool, captured: Option<f64>, x: f64, y: f64, out: &mut Out) -> Value {
        match self.closing.dismiss(plain, captured, x, y) {
            Ok(None) => json!({"dismissed": false}),
            Ok(Some(target)) if self.erase(target, out) => json!({"dismissed": true, "text": closing::DISMISSED}),
            Ok(Some(_)) => json!({"dismissed": false, "failure": closing::CHANGED}),
            Err(failure) => json!({"dismissed": false, "failure": failure}),
        }
    }

    pub fn drag(&mut self, phase: &str, x: f64, y: f64, out: &mut Out) -> Option<()> {
        let origin = self.origin();
        if let Some(moved) = self.closing.drag(&self.desktop, phase, x - origin.0, y - origin.1)? {
            self.desktop.displace(&moved);
            out.effects.push(json!({"op": "move", "surface": Value::Null, "marks": moved.keys,
                                    "by": [moved.by.0, moved.by.1], "front": moved.front}));
        }
        Some(())
    }

    pub fn composers(&mut self, composers: Composers, now: f64, out: &mut Out) {
        let frame = self.desktop_frame.map(|frame| (frame.bounds, frame.density));
        let dragging = self.closing.dragging();
        self.avoidance.place(&mut self.desktop, composers, frame.filter(|_| !dragging), now, |moved, spring| {
            out.effects.push(json!({"op": "move", "surface": Value::Null, "marks": moved.keys,
                                    "by": [moved.by.0, moved.by.1], "front": false,
                                    "spring": spring.map(|spring| spring.json())}));
        });
    }

    pub fn clear_desktop(&mut self, out: &mut Out) {
        self.avoidance.forget();
        self.closing.stop();
        self.drafting.draft = None;
        self.desktop = Surface::default();
        self.desktop_frame = None;
        self.desktop_paused = false;
        out.effects.push(json!({"op": "clear", "surface": Value::Null}));
    }

    pub fn clear(&mut self, out: &mut Out) {
        self.drafting.halt();
        self.clear_desktop(out);
        for canvas in self.active.values_mut() {
            canvas.surface.interrupt(json!(canvas.key), out);
        }
    }

    pub fn pause(&mut self, out: &mut Out) {
        self.pause_desktop(out);
        for canvas in self.active.values_mut() {
            if canvas.open {
                self.canvas_paused |= canvas.surface.pause(json!(canvas.key), out);
            } else {
                canvas.surface.interrupt(json!(canvas.key), out);
            }
        }
    }

    fn pause_desktop(&mut self, out: &mut Out) {
        self.drafting.halt();
        self.desktop_paused |= self.desktop.pause(Value::Null, out);
    }

    pub fn clear_all(&mut self, session: bool, out: &mut Out) {
        self.clear(out);
        self.forget(|_| true, out);
        self.canvas_paused = false;
        self.cleared = session;
    }

    pub fn feedback(&self) -> Value {
        let paused = self.desktop_paused || self.canvas_paused;
        let notes = [(self.cleared, CLEARED), (paused, PAUSED)];
        let fixed = notes.iter().filter(|note| note.0).map(|note| note.1);
        json!(fixed.chain(self.retooled.iter().map(String::as_str)).collect::<Vec<_>>())
    }

    pub fn take_feedback(&mut self) -> Value {
        let taken = self.feedback();
        (self.cleared, self.desktop_paused, self.canvas_paused) = (false, false, false);
        self.retooled.clear();
        taken
    }

    fn surface(&mut self, key: Option<u64>) -> Option<(&mut Surface, Rect)> {
        match key {
            None => self.desktop_frame.map(|frame| (&mut self.desktop, frame.bounds)),
            Some(key) => self.find(key).map(|canvas| (&mut canvas.surface, canvas.frame.bounds)),
        }
    }

    pub fn play(&mut self, surface: Option<u64>, now: f64, report: impl FnMut(u64, f64, f64) -> bool) -> bool {
        let reduced = self.reduced;
        self.surface(surface).is_some_and(|(surface, _)| {
            surface.writers.cursors.reduced = reduced;
            surface.play(now, report)
        })
    }

    pub fn cursors(&mut self, surface: Option<u64>) -> Option<&mut Cursors> {
        self.surface(surface).map(|(surface, _)| &mut surface.writers.cursors)
    }

    pub fn reduce(&mut self, reduced: bool) {
        self.reduced = reduced;
    }

    pub fn plan(&mut self, surface: Option<u64>, fresh: bool) -> Option<Plan> {
        self.surface(surface).map(|(surface, bounds)| surface.plan(fresh, bounds.width, bounds.height))
    }

    pub fn path(&mut self, surface: Option<u64>, key: u64, put: impl FnMut(f64, f64)) {
        if let Some((surface, _)) = self.surface(surface) {
            surface.path(key, put);
        }
    }

    pub fn places(&mut self, places: BTreeMap<String, Rect>, out: &mut Out) {
        let known = std::mem::replace(&mut self.places, places);
        let follow = |bounds: Rect| {
            let mut ids = known.iter().filter(|(_, rect)| **rect == bounds).map(|(id, _)| id).peekable();
            if ids.peek().is_none() {
                return Some(bounds);
            }
            let next: Vec<Rect> = ids.filter_map(|id| self.places.get(id).copied()).collect();
            next.iter().find(|rect| **rect == bounds).or(next.first()).copied()
        };
        let mut taken = Vec::new();
        let mut settle = |bounds: Rect| {
            let place = follow(bounds).filter(|place| !taken.contains(place))?;
            taken.push(place);
            Some(place)
        };
        let desktop = self.desktop_frame.map(|frame| settle(frame.bounds));
        let others: Vec<_> = self.others.iter().map(|(frame, _)| settle(frame.bounds)).collect();
        if desktop == Some(None) {
            self.clear_desktop(out);
        }
        let mut settled = others.iter();
        self.forget(|_| settled.next().is_some_and(Option::is_none), out);
        let current = self.desktop_frame.as_mut().map(|frame| (frame, &mut self.desktop));
        let hidden = self.others.iter_mut().map(|(frame, surface)| (frame, surface));
        let mut moved = Vec::new();
        for ((frame, surface), to) in current.into_iter().chain(hidden).zip(desktop.into_iter().chain(others).flatten())
        {
            if frame.bounds != to {
                let sides = |rect: Rect| json!([rect.x, rect.y, rect.width, rect.height]);
                moved.push(json!([sides(frame.bounds), sides(to)]));
                frame.bounds = to;
                surface.extent = (to.width, to.height);
            }
        }
        if !moved.is_empty() {
            self.watch.soon();
            out.effects.push(json!({"op": "rehome", "moves": moved}));
        }
    }

    pub fn displays(&mut self, rects: &[Rect], out: &mut Out) {
        if self.desktop_frame.is_some_and(|frame| !rects.contains(&frame.bounds)) {
            self.clear_desktop(out);
        }
        self.forget(|bounds| !rects.contains(&bounds), out);
    }

    pub fn complete_task(&mut self, out: &mut Out) {
        self.drafting = Drafting::default();
        self.desktop.interrupt(Value::Null, out);
        for canvas in self.active.values_mut() {
            canvas.surface.interrupt(json!(canvas.key), out);
        }
        self.listing = None;
        if self.active.is_empty() {
            return;
        }
        let completed: Vec<Canvas> = std::mem::take(&mut self.active).into_values().collect();
        self.retained.splice(0..0, completed);
        self.trim_retained(RETAINED_BYTES, out);
        out.changed = true;
    }

    /// Evicts the oldest closed retained canvas (else the last one) until at
    /// most 64 stay within `budget` bytes.
    pub fn trim_retained(&mut self, budget: u64, out: &mut Out) {
        let mut bytes: u64 = self.retained.iter().map(|canvas| canvas.surface.bytes()).sum();
        while !self.retained.is_empty() && (self.retained.len() > RETAINED_LIMIT || bytes > budget) {
            let oldest_closed = (0..self.retained.len())
                .filter(|&index| !self.retained[index].open)
                .min_by_key(|&index| self.retained[index].closed_at);
            let evicted = self.retained.remove(oldest_closed.unwrap_or(self.retained.len() - 1));
            bytes -= evicted.surface.bytes();
            evicted.discard(out);
            out.changed = true;
        }
    }

    pub fn disconnect(&mut self, retained: bool, out: &mut Out) {
        self.drafting = Drafting::default();
        if retained {
            self.clear_desktop(out);
            self.forget(|_| true, out);
            (self.cleared, self.canvas_paused) = (false, false);
        } else {
            self.pause_desktop(out);
        }
        self.listing = None;
        if self.active.is_empty() && (!retained || self.retained.is_empty()) {
            return;
        }
        for canvas in std::mem::take(&mut self.active).into_values() {
            canvas.discard(out);
        }
        if retained {
            for canvas in std::mem::take(&mut self.retained) {
                canvas.discard(out);
            }
        }
        out.changed = true;
    }

    /// `resultFields(for:)`: the output of the last `canvas.list` with this id.
    pub fn result(&self, command: &Value) -> Value {
        match &self.listing {
            Some((id, output))
                if string(command.get("type")) == Some("computer.canvas.list")
                    && string(command.get("id")).unwrap_or_default() == id =>
            {
                json!({"output": output})
            }
            _ => json!({}),
        }
    }

    pub fn items(&self) -> Value {
        let active = self.active.values().map(|canvas| canvas.item(false));
        Value::Array(active.chain(self.retained.iter().map(|canvas| canvas.item(true))).collect())
    }

    pub fn counts(&self) -> Value {
        let desktop = self.desktop.marks.len();
        let canvases: Map<String, Value> = self
            .active
            .values()
            .map(|canvas| (canvas.id.clone(), json!(if canvas.open { canvas.surface.marks.len() } else { 0 })))
            .collect();
        let rendered = desktop + self.active.values().map(|canvas| canvas.surface.marks.len()).sum::<usize>();
        json!({"rendered": rendered, "desktop": desktop, "canvases": canvases})
    }

    /// Everything, for fixtures and probes.
    pub fn state(&self) -> Value {
        let canvas = |canvas: &Canvas, retained: bool| {
            json!({"canvas": canvas.key, "id": canvas.id, "title": canvas.title, "open": canvas.open,
                   "retained": retained, "closedAt": canvas.closed_at, "rect": canvas.rect(),
                   "frame": [canvas.frame.width, canvas.frame.height], "surface": canvas.surface.state()})
        };
        let canvases: Vec<Value> = self
            .active
            .values()
            .map(|c| canvas(c, false))
            .chain(self.retained.iter().map(|c| canvas(c, true)))
            .collect();
        let mut state = json!({
            "desktop": self.desktop.state(),
            "desktopFrame": self.desktop_frame.map(|frame| json!({"width": frame.width, "height": frame.height,
                                                                    "bounds": frame.rect_json()})),
            "canvases": canvases,
            "listing": self.listing.as_ref().map(|(id, _)| id.clone()),
        });
        if !self.others.is_empty() {
            let others = self.others.iter();
            state["displays"] =
                others.map(|(frame, surface)| json!([frame.rect_json(), surface.marks.len()])).collect();
        }
        state
    }
}

/// One drawing command on one surface; `false` when the command draws nothing
/// here (an unknown ink tool or gesture, or not a drawing type).
fn draw(
    kind: &str,
    fields: &Map<String, Value>,
    area: Area,
    shift: (f64, f64),
    surface: &mut Surface,
    cx: &mut Context,
) -> Result<bool, Unsupported> {
    if kind == "computer.ink" {
        return ink::apply(fields, area, surface, cx);
    }
    let Some(Value::Object(mut value)) = mark(kind, fields, area)? else { return Ok(false) };
    let named = fields.get("style").and_then(|style| style.get("color")).is_some_and(|color| !color.is_null());
    if let Some(Value::Object(label)) = value.get_mut("label") {
        Backing::Off.dress(label, named, &cx.palette);
    }
    let [r, g, b, _] = cx.palette.text;
    if value.get("tint") == Some(&Value::Null) && r + g + b > 1.5 {
        value.insert("fill".into(), json!(DARK_PLATTER));
    }
    translate(&mut value, shift);
    surface.append(value, None, 0, cx);
    Ok(true)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_resized_display_resizes_its_drawings() {
        let bounds = |x: f64, width: f64| Rect::new(x, 0.0, width, 720.0);
        let frame = |bounds: Rect| Frame { width: 1280, height: 720, bounds, density: 1.0 };
        let places = |a: Rect, b: Rect| BTreeMap::from([("a".to_owned(), a), ("b".to_owned(), b)]);
        let mut board = Board { desktop_frame: Some(frame(bounds(0.0, 1280.0))), ..Board::default() };
        board.others.push((frame(bounds(1280.0, 1280.0)), Surface::default()));
        let mut out = Out::default();
        board.places(places(bounds(0.0, 1280.0), bounds(1280.0, 1280.0)), &mut out);
        assert!(out.effects.is_empty());
        board.places(places(bounds(0.0, 640.0), bounds(640.0, 800.0)), &mut out);
        assert_eq!(board.desktop.extent, (640.0, 720.0));
        assert_eq!(board.others[0].1.extent, (800.0, 720.0));
    }
}
