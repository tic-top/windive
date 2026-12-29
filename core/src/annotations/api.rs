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

use serde_json::{Value, json};

use super::avoidance::{Composers, Placement, PlatterSpring};
use super::board::{Board, Frame, Out, Palette, Refusal};
use super::closing::Pointer;
use super::marker::{Marker, cover, layer, levels, shade, spread};
use super::motion::{Point, distance, smooth};
use super::pen::{Nib, Pen, Stamp};
use super::windows::{Region, Window};
use super::{Area, color, mark};
use crate::commands::value::{integer, number, string, unsigned};
use crate::inspection::geometry::Rect;

/// Version of the effect and shape sets; bump it when either changes.
pub const EFFECT_VERSION: u32 = 5;
pub const EFFECT_KINDS: [&str; 14] = [
    "draw",
    "clear",
    "interrupt",
    "selection",
    "copy",
    "open",
    "show",
    "close",
    "discard",
    "display",
    "forget",
    "rehome",
    "regions",
    "move",
];
pub const SHAPES: [&str; 8] = ["rect", "roundedRect", "ellipse", "arc", "lines", "polygon", "label", "image"];

fn area(frame: &Value) -> Option<Area> {
    Some(self::frame(frame)?.area())
}

fn rect(value: &Value) -> Option<Rect> {
    let mut rect = [0.0; 4];
    for (slot, value) in rect.iter_mut().zip(value.as_array().filter(|sides| sides.len() == 4)?) {
        *slot = number(Some(value))?;
    }
    let [x, y, width, height] = rect;
    Some(Rect { x, y, width, height })
}

fn window(value: &Value) -> Option<Window> {
    let flag = |key: &str| value.get(key).is_none_or(|flag| flag == &Value::Bool(true));
    Some(Window {
        id: unsigned(value.get("id"))?,
        rect: rect(value.get("rect")?)?,
        normal: flag("normal"),
        covers: flag("covers"),
    })
}

fn frame(frame: &Value) -> Option<Frame> {
    let bounds = rect(frame.get("bounds")?)?;
    let (width, height) = (integer(frame.get("width"))?, integer(frame.get("height"))?);
    Some(Frame { width, height, bounds, density: number(frame.get("density")).unwrap_or(1.0) })
}

fn bad() -> Value {
    json!({"error": "badRequest"})
}

fn point(value: &Value) -> Option<Point> {
    let pair = value.as_array().filter(|pair| pair.len() == 2)?;
    Some((number(pair.first())?, number(pair.get(1))?))
}

fn points(value: Option<&Value>) -> Option<Vec<Point>> {
    value?.as_array()?.iter().map(point).collect()
}

fn rounded(value: f64) -> f64 {
    (value * 1e9).round() / 1e9
}

fn pair(point: Point) -> Value {
    json!([rounded(point.0), rounded(point.1)])
}

fn ink_smooth(request: &Value) -> Option<Value> {
    let incoming = request.get("tangent").filter(|value| !value.is_null()).map(point);
    let path = smooth(
        &points(request.get("points"))?,
        incoming.map_or(Some(None), |tangent| tangent.map(Some))?,
        number(request.get("strength"))?,
    );
    let points: Vec<Value> = path.points.into_iter().map(pair).collect();
    Some(json!({"ok": {"points": points, "length": rounded(path.length), "tangent": path.tangent.map(pair)}}))
}

fn ink_pen(request: &Value) -> Option<Value> {
    let field = |key: &str| number(request.get(key));
    let nib = Nib {
        width: field("width")?,
        concentration: field("alpha")?,
        height: field("height")?,
        seed: unsigned(request.get("seed"))?,
    };
    let mut stamps = Vec::new();
    let mut put = |stamp: Stamp| stamps.push([stamp.x, stamp.y, stamp.radius, stamp.keep].map(rounded));
    let mut pen = Pen::new(request.get("at").and_then(point)?);
    pen.begin(&nib, &mut put);
    for frame in request.get("frames")?.as_array()? {
        let route = points(frame.get("points"))?;
        let length = route.iter().scan((pen.x, pen.y), |at, &to| Some(distance(std::mem::replace(at, to), to))).sum();
        let left = number(frame.get("left"));
        pen.advance(&nib, route.into_iter(), length, left, number(frame.get("seconds"))?, &mut put);
    }
    Some(json!({"ok": {"stamps": stamps, "speed": rounded(pen.speed), "pressure": rounded(pen.pressure),
                      "distance": rounded(pen.distance)}}))
}

fn ink_marker(request: &Value) -> Option<Value> {
    let route = points(request.get("points"))?;
    let (columns, rows) = (unsigned(request.get("columns"))?, unsigned(request.get("rows"))?);
    let alpha = unsigned(request.get("alpha")).and_then(|alpha| u8::try_from(alpha).ok())?;
    let width = number(request.get("width"))?;
    if columns * rows > 65_536 {
        return None;
    }
    let mut cells = vec![0; (columns * rows) as usize];
    let mut marker = Marker::new(*route.first()?);
    for &to in &route[1..] {
        if let Some((outline, before)) = marker.move_to(to, width) {
            cover(&outline, &before, columns as i64, rows as i64, |x, y, mask| {
                cells[y * columns as usize..][x].iter_mut().for_each(|cell| *cell = layer(*cell, spread(mask)));
            });
        }
    }
    let levels = levels(alpha);
    let shades: Vec<Vec<u8>> = cells
        .chunks((columns as usize).max(1))
        .map(|row| row.iter().map(|&cell| shade(cell, &levels)).collect())
        .collect();
    Some(json!({"ok": shades}))
}

fn platter_spring(request: &Value) -> Option<Value> {
    let spring = request.get("spring")?;
    let (initial, velocity) = (point(spring.get("initial")?)?, point(spring.get("velocity")?)?);
    let spring = PlatterSpring {
        start: number(spring.get("start"))?,
        initial_x: initial.0,
        initial_y: initial.1,
        velocity_x: velocity.0,
        velocity_y: velocity.1,
    };
    let offset = spring.offset(number(request.get("now"))?);
    Some(json!({"ok": {"offset": pair((offset.x, offset.y)), "settled": offset.settled}}))
}

fn indices(value: Option<&Value>, count: usize) -> Option<Vec<bool>> {
    let mut set = vec![false; count];
    for index in value.map_or(Some(Vec::new()), |value| value.as_array().cloned())? {
        if let Some(slot) = set.get_mut(usize::try_from(unsigned(Some(&index))?).ok()?) {
            *slot = true;
        }
    }
    Some(set)
}

fn platter_offsets(request: &Value) -> Option<Value> {
    let placement = request.get("placement")?;
    let placement = Placement {
        viewport: rect(placement.get("viewport")?)?,
        composers: placement.get("composers")?.as_array()?.iter().map(rect).collect::<Option<_>>()?,
        gap: number(placement.get("gap"))?,
    };
    let rects: Vec<Rect> = request.get("rects")?.as_array()?.iter().map(rect).collect::<Option<_>>()?;
    let sound = |rect: &Rect| rect.finite() && rect.width >= 0.0 && rect.height >= 0.0;
    if !(placement.gap.is_finite() && placement.gap >= 0.0)
        || !sound(&placement.viewport)
        || !placement.composers.iter().chain(&rects).all(sound)
    {
        return None;
    }
    let (linked, forced) = (indices(request.get("linked"), rects.len())?, indices(request.get("forced"), rects.len())?);
    let offsets = super::avoidance::offsets(&placement, &rects, &linked, &forced);
    Some(json!({"ok": offsets.into_iter().map(pair).collect::<Vec<_>>()}))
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
        Some("buttonFade") => button_fade(request).unwrap_or_else(bad),
        Some("labelText") => reply(super::label_text(request.get("value")).map(|text| json!(text))),
        Some("labelDirection") => super::cursor_api::direction(request).unwrap_or_else(bad),
        Some("labelLayout") => super::cursor_api::layout(request).unwrap_or_else(bad),
        Some("color") => match request.get("value") {
            Some(value) => reply(color(value).map(|rgba| json!(rgba))),
            None => bad(),
        },
        Some("inkSmooth") => ink_smooth(request).unwrap_or_else(bad),
        Some("inkPen") => ink_pen(request).unwrap_or_else(bad),
        Some("inkMarker") => ink_marker(request).unwrap_or_else(bad),
        Some("platterSpring") => platter_spring(request).unwrap_or_else(bad),
        Some("platterOffsets") => platter_offsets(request).unwrap_or_else(bad),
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

fn target(request: &Value) -> Option<Point> {
    point(request.get("point")?)
}

fn pointer(request: &Value) -> Option<Pointer> {
    let (x, y) = target(request)?;
    let flag = |key: &str| request.get(key) == Some(&Value::Bool(true));
    Some(Pointer {
        x,
        y,
        scale: number(request.get("scale")).unwrap_or(1.0),
        now: number(request.get("now"))?,
        visible: rect(request.get("visible")?)?,
        pressed: flag("pressed"),
        modified: flag("modified"),
        concealed: flag("concealed"),
    })
}

fn palette(request: &Value) -> Option<Palette> {
    let mut palette = Palette::default();
    let slots = [("accent", &mut palette.accent), ("text", &mut palette.text), ("window", &mut palette.window)];
    for (key, slot) in slots {
        if let Some(value) = request.get(key).filter(|value| !value.is_null()) {
            let channels = value.as_array().filter(|channels| channels.len() == 4)?;
            for (channel, value) in slot.iter_mut().zip(channels) {
                *channel = number(Some(value)).filter(|value| (0.0..=1.0).contains(value))?;
            }
        }
    }
    Some(palette)
}

fn effects(out: Out) -> serde_json::Map<String, Value> {
    let mut reply = serde_json::Map::new();
    reply.insert("changed".into(), json!(out.changed));
    reply.insert("effects".into(), Value::Array(out.effects));
    if let Some(output) = out.output {
        reply.insert("output".into(), output);
    }
    if out.place {
        reply.insert("place".into(), json!(true));
    }
    reply
}

fn session(board: &mut Board, request: &Value) -> Option<Value> {
    let mut out = Out::default();
    let canvas = || unsigned(request.get("canvas"));
    let surface = || match request.get("surface")? {
        Value::Null => Some(None),
        value => unsigned(Some(value)).map(Some),
    };
    match string(request.get("op"))? {
        "perform" => {
            let command = request
                .get("command")
                .filter(|c| string(c.get("type")).is_some() && c.get("fields").is_some_and(Value::is_object))?;
            let frame = request.get("frame").and_then(frame)?;
            let result = board.perform(command, frame, palette(request)?, &mut out);
            board.flush(&mut out);
            let mut reply = effects(out);
            reply.insert("handled".into(), json!(result.unwrap_or(true)));
            if let Err(refusal) = result {
                let code = match refusal {
                    Refusal::Unsupported => "unsupported",
                    Refusal::TooManyCanvases => "tooManyCanvases",
                    Refusal::Interrupted => "interrupted",
                };
                reply.insert("refused".into(), json!(code));
            }
            return Some(json!({"ok": reply}));
        }
        "preview" => {
            let draft = request.get("draft")?;
            let id = string(draft.get("id"));
            let growing = match draft.get("fields").and_then(Value::as_object) {
                Some(fields) => Some((fields, request.get("frame").and_then(frame)?)),
                None => None,
            };
            board.preview(id, growing, palette(request)?, &mut out);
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
        "pause" => board.pause(&mut out),
        "clearAll" => board.clear_all(request.get("session")?.as_bool()?, &mut out),
        "feedback" => return Some(json!({"ok": board.feedback()})),
        "takeFeedback" => return Some(json!({"ok": board.take_feedback()})),
        "displays" => {
            let rects = request.get("rects")?.as_array()?.iter().map(rect).collect::<Option<Vec<_>>>()?;
            board.displays(&rects, &mut out);
        }
        "places" => {
            let places = request
                .get("displays")?
                .as_array()?
                .iter()
                .map(|display| Some((display.get(0)?.as_str()?.to_owned(), rect(display.get(1)?)?)));
            board.places(places.collect::<Option<_>>()?, &mut out);
        }
        "select" => board.select(rect(request.get("rect")?)?, &mut out),
        "composers" => {
            let rects = request.get("composers")?.as_array()?.iter().map(rect).collect::<Option<Vec<_>>>()?;
            let visible = rect(request.get("visible")?)?;
            let reduced = request.get("reduced")?.as_bool()?;
            let now = number(request.get("now")).filter(|now| now.is_finite())?;
            if !visible.finite() || !rects.iter().all(Rect::finite) {
                return None;
            }
            board.composers(Composers { visible, rects, reduced }, now, &mut out);
        }
        "regions" => {}
        "hover" => {
            let obstacles = match request.get("obstacles") {
                Some(rects) => rects.as_array()?.iter().map(rect).collect::<Option<Vec<_>>>()?,
                None => Vec::new(),
            };
            return Some(json!({"ok": board.hover(pointer(request)?, &obstacles).json()}));
        }
        "probed" => {
            let alpha = request.get("alpha")?.as_array()?.iter().map(|value| integer(Some(value)));
            let alpha = alpha.map(|value| value.map(|value| value.clamp(0, 255) as u8)).collect::<Option<Vec<_>>>()?;
            return Some(json!({"ok": board.probed(&alpha).json()}));
        }
        "press" => {
            let (x, y) = target(request)?;
            board.press(string(request.get("phase"))?, x, y, &mut out)?;
        }
        "drag" => {
            let (x, y) = target(request)?;
            board.drag(string(request.get("phase"))?, x, y, &mut out)?;
        }
        "dismiss" => {
            let (x, y) = target(request)?;
            let captured = number(request.get("captured"));
            let answer = board.dismiss(request.get("plain")?.as_bool()?, captured, x, y, &mut out);
            board.flush(&mut out);
            let mut reply = effects(out);
            reply.extend(answer.as_object().cloned().unwrap_or_default());
            return Some(json!({"ok": reply}));
        }
        "extent" => {
            board.extent(unsigned(request.get("key"))?, rect(request.get("rect")?)?);
            return Some(json!({"ok": null}));
        }
        "watch" => {
            let wait = board.watch(number(request.get("now"))?, request.get("starting")?.as_bool()?);
            return Some(json!({"ok": wait}));
        }
        "windows" => {
            let windows = request.get("windows")?.as_array()?.iter().map(window).collect::<Option<Vec<_>>>()?;
            let (now, frame) = (number(request.get("now"))?, number(request.get("frame"))?);
            let mut hits = Vec::new();
            board.windows(windows.into_iter(), now, frame, |window, x, y| hits.push(json!([window, x, y])));
            return Some(json!({"ok": hits}));
        }
        "follow" => {
            let answers = request.get("hits")?.as_array()?.iter().map(Value::as_bool).collect::<Option<Vec<_>>>()?;
            let mut answers = answers.into_iter();
            let follow = board.follow(number(request.get("now"))?, || answers.next().unwrap_or(true));
            let regions: Vec<Value> = board.regions().iter().map(Region::placement).collect();
            return Some(json!({"ok": {"redraw": follow.redraw, "regrouped": follow.regrouped, "wait": follow.wait,
                                      "regions": regions}}));
        }
        "plan" => {
            let plan = board.plan(surface()?, request.get("fresh")?.as_bool()?)?;
            let step = |step: super::Step| json!([step.from, step.until, step.rebuild]);
            let dirty = json!([plan.dirty.x, plan.dirty.y, plan.dirty.width, plan.dirty.height]);
            return Some(
                json!({"ok": {"shapes": step(plan.shapes), "ink": step(plan.ink), "dirty": dirty, "live": plan.live}}),
            );
        }
        "path" => {
            let mut points = Vec::new();
            board.path(surface()?, unsigned(request.get("key"))?, |x, y| points.push(json!([x, y])));
            return Some(json!({"ok": points}));
        }
        "configure" => {
            let setting = |key: &str| match request.get(key) {
                None | Some(Value::Null) => Some(None),
                value => number(value).filter(|value| value.is_finite()).map(Some),
            };
            let tools = match request.get("tools") {
                None | Some(Value::Null) => None,
                Some(list) => Some(list.as_array()?.iter().map(Value::as_str).collect::<Option<Vec<_>>>()?),
            };
            let session = matches!(request.get("session"), Some(Value::Bool(true)));
            let tuning = board.configure(setting("speed")?, setting("smoothing")?, tools.as_deref(), session);
            return Some(json!({"ok": {"speed": tuning.speed, "smoothing": tuning.smoothing, "tools": tuning.tools}}));
        }
        "play" => {
            let surface = surface()?;
            let mut drawn = Vec::new();
            let playing = board.play(surface, number(request.get("now"))?, |key, done, length| {
                drawn.push(json!([key, done, length]));
                true
            });
            return Some(json!({"ok": {"playing": playing, "drawn": drawn}}));
        }
        "stillness" | "note" | "cursor" => return super::cursor_api::session(board, request, surface),
        "result" => return Some(json!({"ok": board.result(request.get("command")?)})),
        "items" => return Some(json!({"ok": board.items()})),
        "counts" => return Some(json!({"ok": board.counts()})),
        "state" => return Some(json!({"ok": board.state()})),
        _ => return None,
    }
    board.flush(&mut out);
    Some(json!({"ok": effects(out)}))
}

fn button_fade(request: &Value) -> Option<Value> {
    let number = |key: &str| request.get(key).and_then(Value::as_f64);
    let flag = |key: &str| request.get(key).and_then(Value::as_bool);
    let fade = super::closing::fade(number("from")?, flag("shown")?, flag("still")?, number("elapsed")?);
    let round = |value: f64| (value * 1e6).round() / 1e6;
    Some(json!({"ok": {"opacity": round(fade.opacity), "scale": round(fade.scale), "settled": fade.settled}}))
}

const SESSION_OPS: [&str; 40] = [
    "perform",
    "preview",
    "show",
    "close",
    "remove",
    "clear",
    "clearDesktop",
    "completeTask",
    "trimRetained",
    "disconnect",
    "reset",
    "pause",
    "clearAll",
    "feedback",
    "takeFeedback",
    "play",
    "plan",
    "path",
    "displays",
    "places",
    "result",
    "items",
    "counts",
    "state",
    "select",
    "composers",
    "regions",
    "extent",
    "watch",
    "windows",
    "follow",
    "configure",
    "hover",
    "probed",
    "press",
    "drag",
    "dismiss",
    "stillness",
    "note",
    "cursor",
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
