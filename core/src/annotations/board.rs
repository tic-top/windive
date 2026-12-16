//! Annotation state of one realtime session: the desktop surface, the canvas
//! registry (`RealtimeAnnotations` in Swift and C#) and each surface's marks,
//! pens, selection and copied ink. The core decides; the host draws. Every
//! reply lists `effects` in order, which the host applies to its windows and
//! native mark lists (keyed by the mark `key`), and the next desktop expiry.
//!
//! Limits: 64 active canvases and 32 listed ones
//! (`too_many_canvases`), 64 desktop marks, 256 marks per canvas, 64 retained
//! canvases within 128 MiB. Clocks are seconds on any host epoch, passed in.

use std::collections::BTreeMap;

use serde_json::{Map, Value, json};

use super::{Area, Unsupported, ink, mark};
use crate::commands::value::{integer, is_control, is_space, string};
use crate::inspection::geometry::Rect;

pub const DESKTOP_MARKS: usize = 64;
pub const CANVAS_MARKS: usize = 256;
pub const CANVAS_LIMIT: usize = 64;
pub const LIST_LIMIT: usize = 32;
pub const RETAINED_LIMIT: usize = 64;
pub const RETAINED_BYTES: u64 = 128 * 1024 * 1024;
/// Seconds a desktop mark stays after its playback ends.
pub const LINGER: f64 = 6.0;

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
}

impl Frame {
    pub fn area(&self) -> Area {
        Area {
            width: self.width,
            height: self.height,
            bounds_width: self.bounds.width,
            bounds_height: self.bounds.height,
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
}

#[derive(Clone, Debug)]
pub(super) struct Mark {
    pub key: u64,
    pub id: Option<String>,
    pub image: u64,
    pub bytes: u64,
    pub expires: f64,
    pub value: Map<String, Value>,
}

/// The copied ink of a selection: the host keeps the pixels under `key`.
#[derive(Clone, Debug)]
pub(super) struct Copy {
    pub key: u64,
    pub origin: (f64, f64),
    pub size: (f64, f64),
    pub bytes: u64,
}

#[derive(Clone, Debug)]
pub(super) struct Pen {
    pub position: Option<(f64, f64)>,
    pub held: bool,
    pub color: Option<[f64; 4]>,
    pub size: Option<f64>,
    pub speed: f64,
    pub ready: Option<f64>,
}

impl Default for Pen {
    fn default() -> Self {
        Pen { position: None, held: false, color: None, size: None, speed: 480.0, ready: None }
    }
}

#[derive(Debug)]
pub(super) struct Surface {
    pub limit: usize,
    pub marks: Vec<Mark>,
    pub tools: BTreeMap<String, Pen>,
    pub background: Option<[f64; 4]>,
    pub hide: bool,
    pub selection: Vec<(f64, f64)>,
    pub copy: Option<Copy>,
}

impl Surface {
    fn new(limit: usize) -> Self {
        Surface {
            limit,
            marks: Vec::new(),
            tools: BTreeMap::new(),
            background: None,
            hide: false,
            selection: Vec::new(),
            copy: None,
        }
    }

    /// Adds a mark: a mark with the same `id` is replaced, and the oldest
    /// one goes when the surface is full.
    pub fn append(&mut self, mut value: Map<String, Value>, expires: f64, image: u64, cx: &mut Context) {
        *cx.serial += 1;
        let key = *cx.serial;
        value.insert("key".into(), json!(key));
        value.entry("ink").or_insert(json!(false));
        value.entry("erases").or_insert(json!(false));
        value.insert("expires".into(), json!(expires));
        let id = value.get("id").and_then(Value::as_str).map(str::to_owned);
        let mut removed = Vec::new();
        if let Some(id) = &id {
            self.marks.retain(|mark| {
                let keep = mark.id.as_deref() != Some(id);
                if !keep {
                    removed.push(mark.key);
                }
                keep
            });
        }
        if self.marks.len() >= self.limit && !self.marks.is_empty() {
            removed.push(self.marks.remove(0).key);
        }
        let points = value.get("points").and_then(Value::as_array).map_or(1, Vec::len) as u64;
        let text =
            value.get("label").and_then(|label| label.get("text")).and_then(Value::as_str).map_or(0, str::len) as u64;
        let bytes = 256 + 16 * points + id.as_ref().map_or(0, |id| id.len() as u64) + text + image;
        cx.out.effects.push(json!({"op": "draw", "surface": cx.target, "remove": removed, "add": value}));
        self.marks.push(Mark { key, id, image, bytes, expires, value });
    }

    pub fn selection_effect(&self, cx: &mut Context) {
        let points: Vec<Value> = self.selection.iter().map(|(x, y)| json!([x, y])).collect();
        cx.out.effects.push(json!({"op": "selection", "surface": cx.target, "points": points}));
    }

    fn bytes(&self) -> u64 {
        self.marks.iter().map(|mark| mark.bytes).sum()
    }

    /// Stops playback (every mark shows complete) and forgets pens,
    /// background, selection and copied ink.
    fn interrupt(&mut self, target: Value, out: &mut Out) {
        for mark in &mut self.marks {
            if mark.value.contains_key("motion") {
                mark.value.insert("motion".into(), Value::Null);
            }
        }
        self.tools.clear();
        self.background = None;
        self.hide = false;
        self.selection.clear();
        self.copy = None;
        out.effects.push(json!({"op": "interrupt", "surface": target}));
    }

    fn expire(&mut self, now: f64, out: &mut Out) {
        let mut removed = Vec::new();
        self.marks.retain(|mark| {
            let keep = mark.expires > now;
            if !keep {
                removed.push(mark.key);
            }
            keep
        });
        if !removed.is_empty() {
            out.effects.push(json!({"op": "draw", "surface": Value::Null, "remove": removed}));
        }
    }

    fn state(&self) -> Value {
        let tools: Map<String, Value> = self
            .tools
            .iter()
            .map(|(name, pen)| {
                let position = pen.position.map(|(x, y)| json!([x, y]));
                let pen = json!({"position": position, "held": pen.held, "color": pen.color, "size": pen.size,
                                 "speed": pen.speed, "ready": pen.ready});
                (name.clone(), pen)
            })
            .collect();
        let copy = self.copy.as_ref().map(|copy| {
            json!({"copy": copy.key, "rect": [copy.origin.0, copy.origin.1, copy.size.0, copy.size.1], "bytes": copy.bytes})
        });
        json!({
            "marks": self.marks.iter().map(|mark| Value::Object(mark.value.clone())).collect::<Vec<_>>(),
            "tools": tools,
            "background": self.background,
            "hideBackground": self.hide,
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

/// What a drawing call needs besides its surface.
pub(super) struct Context<'a> {
    pub serial: &'a mut u64,
    pub target: Value,
    pub now: f64,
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
    Ok((name.to_owned(), title.to_owned(), Frame { width, height, bounds: rect }))
}

#[derive(Debug, Default)]
pub struct Board {
    serial: u64,
    order: u64,
    desktop: Surface,
    desktop_frame: Option<Frame>,
    active: BTreeMap<String, Canvas>,
    retained: Vec<Canvas>,
    listing: Option<(String, Value)>,
}

impl Board {
    /// The earliest desktop expiry, when the host should call `tick`.
    pub fn expires(&self) -> Option<f64> {
        self.desktop.marks.iter().map(|mark| mark.expires).reduce(f64::min)
    }

    pub fn perform(&mut self, command: &Value, frame: Frame, now: f64, out: &mut Out) -> Result<bool, Refusal> {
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
            _ => {}
        }
        if let Some(target) = fields.get("canvas_id").filter(|value| !value.is_null()) {
            let canvas = target
                .as_str()
                .and_then(|id| self.active.get_mut(id))
                .filter(|canvas| canvas.open)
                .ok_or(Refusal::Unsupported)?;
            let area = canvas.frame.area();
            let mut cx = Context { serial: &mut self.serial, target: json!(canvas.key), now, out };
            return match draw(kind, fields, area, &mut canvas.surface, &mut cx)? {
                true => Ok(true),
                false => Err(Refusal::Unsupported),
            };
        }
        if self.desktop_frame.is_some_and(|previous| previous != frame) {
            self.clear_desktop(out);
        }
        self.desktop_frame = Some(frame);
        self.desktop.expire(now, out);
        let mut cx = Context { serial: &mut self.serial, target: Value::Null, now, out };
        Ok(draw(kind, fields, frame.area(), &mut self.desktop, &mut cx)?)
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

    pub fn clear_desktop(&mut self, out: &mut Out) {
        self.desktop = Surface::default();
        self.desktop_frame = None;
        out.effects.push(json!({"op": "clear", "surface": Value::Null}));
    }

    pub fn clear(&mut self, out: &mut Out) {
        self.clear_desktop(out);
        for canvas in self.active.values_mut() {
            canvas.surface.interrupt(json!(canvas.key), out);
        }
    }

    pub fn complete_task(&mut self, out: &mut Out) {
        self.clear(out);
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
        self.clear_desktop(out);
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

    pub fn tick(&mut self, now: f64, out: &mut Out) {
        self.desktop.expire(now, out);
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

    /// Mark counts: desktop marks that have not expired at `now` (all of
    /// them without `now`), plus each open active canvas.
    pub fn counts(&self, now: Option<f64>) -> Value {
        let desktop = self.desktop.marks.iter().filter(|mark| now.is_none_or(|now| mark.expires > now)).count();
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
        json!({
            "desktop": self.desktop.state(),
            "desktopFrame": self.desktop_frame.map(|frame| json!({"width": frame.width, "height": frame.height,
                                                                    "bounds": frame.rect_json()})),
            "canvases": canvases,
            "listing": self.listing.as_ref().map(|(id, _)| id.clone()),
        })
    }
}

/// One drawing command on one surface; `false` when the command draws nothing
/// here (an unknown ink tool or gesture, or not a drawing type).
fn draw(
    kind: &str,
    fields: &Map<String, Value>,
    area: Area,
    surface: &mut Surface,
    cx: &mut Context,
) -> Result<bool, Unsupported> {
    if kind == "computer.ink" {
        return ink::apply(fields, area, surface, cx);
    }
    let Some(Value::Object(value)) = mark(kind, fields, area)? else { return Ok(false) };
    let expires = cx.now + LINGER;
    surface.append(value, expires, 0, cx);
    Ok(true)
}
