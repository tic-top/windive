//! JSON protocol of `skydive_annotations_call` (core/include/SkydiveCore.h).
//!
//! Stateless ops (the handle may be null):
//! - `mark {command: {type, fields}, frame: {width, height, bounds: [x, y, w, h]}}`
//!   replies `{"ok": mark}` for a shape or label, `{"ok": null}` for other
//!   commands, or `{"error": "unsupported"}`. A mark is `{"shape": "rect" |
//!   "roundedRect" | "ellipse" | "arc" | "lines" | "label", "id"?, "rect"?:
//!   [x, y, w, h], "corner"?: [cx, cy], "center"?, "radius"?: [rx, ry],
//!   "startDegrees"?, "endDegrees"?, "sweepDegrees"?, "points"?: [[x, y]…],
//!   "at"?: [x, y], "label"?: {text, size, color}, "stroke", "fill", "width"}`
//!   in screen-local points; colours are `[r, g, b, a]` in 0…1.
//! - `labelText {value}` replies `{"ok": text}` when it may be a label (also
//!   for `computer.ink` with `tool: text1`), else `{"error": "unsupported"}`.
//! - `color {value}` replies `{"ok": [r, g, b, a]}` or `{"error": "unsupported"}`.
//! - `fixtureTranscript {fixture}` (tests/fixtures/annotations).
//! - `effectKinds` replies `{version, kinds, shapes}`: the closed sets of
//!   effect `op`s and mark `shape`s below; hosts switch over them exhaustively.
//!
//! Session ops (on a handle, `board::Board`) reply `{"ok": {"changed",
//! "effects", "expires"}}`: `changed` asks the host to refresh its canvas
//! list, `effects` are applied in order, `expires` is the earliest desktop
//! mark expiry (call `tick` then) or null. `now` is seconds on the host's
//! monotonic clock.
//! - `perform {command: {type, id?, fields}, frame, now}` adds `"handled"`
//!   (false: not an annotation command), `"refused"` (`"unsupported"` or
//!   `"tooManyCanvases"`, still with effects to apply) and `"output"` for
//!   `computer.canvas.list`.
//! - `show`, `close`, `remove {canvas: key}`; `clear`, `clearDesktop`,
//!   `completeTask`, `trimRetained {budget}`, `disconnect`, `reset`, `tick {now}`.
//! - `result {command: {type, id}}` replies `{"ok": {"output"?}}`
//!   (`resultFields(for:)`); `items` replies the canvas list
//!   `[{canvas, id, title, open, retained, bytes}]`; `counts {now?}` replies
//!   `{rendered, desktop, canvases: {id: n}}`; `state` replies everything.
//!
//! Effects: `draw {surface, remove: [key], add?: mark}` (a mark gains `key`,
//! `ink`, `erases`, `expires`; ink strokes `motion: {start, end, speed}` or
//! null; ink labels `label.background` and `label.hideBackground`; new shapes
//! `polygon {points}` (a cut, erasing) and `image {rect, copy}` (a paste)),
//! `clear {surface}`, `interrupt {surface}` (drop motion and selection),
//! `selection {surface, points}`, `copy {surface, copy, rect, clip}` (keep the
//! ink inside `clip` and `rect` as copy `copy`), `open {canvas, id, title,
//! rect, frame}`, `show {canvas, title, rect, moved}`, `close {canvas}` and
//! `discard {canvas}`. `surface` is null for the desktop, else a canvas key.

use serde_json::{Value, json};

use super::board::{Board, Frame, Out, Refusal};
use super::{Area, color, mark};
use crate::commands::value::{integer, number, string, unsigned};
use crate::inspection::geometry::Rect;

/// Version of the effect and shape sets; bump it when either changes.
pub const EFFECT_VERSION: u32 = 1;
pub const EFFECT_KINDS: [&str; 9] =
    ["draw", "clear", "interrupt", "selection", "copy", "open", "show", "close", "discard"];
pub const SHAPES: [&str; 8] = ["rect", "roundedRect", "ellipse", "arc", "lines", "polygon", "label", "image"];

fn area(frame: &Value) -> Option<Area> {
    Some(self::frame(frame)?.area())
}

fn frame(frame: &Value) -> Option<Frame> {
    let bounds = frame.get("bounds")?.as_array().filter(|bounds| bounds.len() == 4)?;
    let mut rect = [0.0; 4];
    for (slot, value) in rect.iter_mut().zip(bounds) {
        *slot = number(Some(value))?;
    }
    let [x, y, width, height] = rect;
    let bounds = Rect { x, y, width, height };
    Some(Frame { width: integer(frame.get("width"))?, height: integer(frame.get("height"))?, bounds })
}

fn bad() -> Value {
    json!({"error": "badRequest"})
}

fn stateless(request: &Value) -> Value {
    let reply = |result: Result<Value, super::Unsupported>| match result {
        Ok(value) => json!({"ok": value}),
        Err(_) => json!({"error": "unsupported"}),
    };
    match string(request.get("op")) {
        Some("mark") => {
            let command = request.get("command");
            let (Some(kind), Some(fields), Some(area)) = (
                string(command.and_then(|c| c.get("type"))),
                command.and_then(|c| c.get("fields")).and_then(Value::as_object),
                request.get("frame").and_then(area),
            ) else {
                return bad();
            };
            reply(mark(kind, fields, area).map(|mark| mark.unwrap_or(Value::Null)))
        }
        Some("effectKinds") => json!({"ok": {"version": EFFECT_VERSION, "kinds": EFFECT_KINDS, "shapes": SHAPES}}),
        Some("labelText") => reply(super::label_text(request.get("value")).map(|text| json!(text))),
        Some("color") => match request.get("value") {
            Some(value) => reply(color(value).map(|rgba| json!(rgba))),
            None => bad(),
        },
        Some("fixtureTranscript") => match request.get("fixture") {
            Some(fixture) => match crate::commands::fixture::replay::<Board>(fixture, call) {
                Ok(calls) => json!({"ok": calls}),
                Err(message) => json!({"error": "badRequest", "message": message}),
            },
            None => bad(),
        },
        _ => bad(),
    }
}

fn effects(board: &Board, out: Out) -> serde_json::Map<String, Value> {
    let mut reply = serde_json::Map::new();
    reply.insert("changed".into(), json!(out.changed));
    reply.insert("effects".into(), Value::Array(out.effects));
    reply.insert("expires".into(), json!(board.expires()));
    if let Some(output) = out.output {
        reply.insert("output".into(), output);
    }
    reply
}

fn session(board: &mut Board, request: &Value) -> Option<Value> {
    let mut out = Out::default();
    let canvas = || unsigned(request.get("canvas"));
    match string(request.get("op"))? {
        "perform" => {
            let command = request
                .get("command")
                .filter(|c| string(c.get("type")).is_some() && c.get("fields").is_some_and(Value::is_object))?;
            let frame = request.get("frame").and_then(frame)?;
            let now = number(request.get("now"))?;
            let result = board.perform(command, frame, now, &mut out);
            let mut reply = effects(board, out);
            reply.insert("handled".into(), json!(result.unwrap_or(true)));
            if let Err(refusal) = result {
                let code = match refusal {
                    Refusal::Unsupported => "unsupported",
                    Refusal::TooManyCanvases => "tooManyCanvases",
                };
                reply.insert("refused".into(), json!(code));
            }
            return Some(json!({"ok": reply}));
        }
        "show" => board.show(canvas()?, &mut out),
        "close" => board.close(canvas()?, &mut out),
        "remove" => board.remove(canvas()?, &mut out),
        "clear" => board.clear(&mut out),
        "clearDesktop" => board.clear_desktop(&mut out),
        "completeTask" => board.complete_task(&mut out),
        "trimRetained" => board.trim_retained(unsigned(request.get("budget"))?, &mut out),
        "disconnect" => board.disconnect(false, &mut out),
        "reset" => board.disconnect(true, &mut out),
        "tick" => board.tick(number(request.get("now"))?, &mut out),
        "result" => return Some(json!({"ok": board.result(request.get("command")?)})),
        "items" => return Some(json!({"ok": board.items()})),
        "counts" => {
            let now = match request.get("now") {
                None | Some(Value::Null) => None,
                value => Some(number(value)?),
            };
            return Some(json!({"ok": board.counts(now)}));
        }
        "state" => return Some(json!({"ok": board.state()})),
        _ => return None,
    }
    Some(json!({"ok": effects(board, out)}))
}

const SESSION_OPS: [&str; 15] = [
    "perform",
    "show",
    "close",
    "remove",
    "clear",
    "clearDesktop",
    "completeTask",
    "trimRetained",
    "disconnect",
    "reset",
    "tick",
    "result",
    "items",
    "counts",
    "state",
];

/// One request; session ops need a handle (`board`).
pub fn call(board: Option<&mut Board>, request: &Value) -> Value {
    let op = string(request.get("op")).unwrap_or_default();
    if !SESSION_OPS.contains(&op) {
        return stateless(request);
    }
    match board {
        Some(board) => session(board, request).unwrap_or_else(bad),
        None => json!({"error": "badRequest", "message": "session op without a handle"}),
    }
}
