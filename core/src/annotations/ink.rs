//! `computer.ink`: pens with a position, colour, size and speed per tool,
//! strokes that play back at the pen speed, the marker (`bg`), the eraser,
//! text notes (`text1`) and the lasso selection with copy, cut and paste
//! (`RealtimeAnnotations.apply`, `.select` and `.mark` in Swift). Points are
//! `"x,y"` strings in frame pixels; `+n`/`-n` are relative to the pen.

use serde_json::{Map, Value, json};

use super::board::{Context, Copy, LINGER, Pen, Surface};
use super::{Area, Unsupported, color, label_text};
use crate::commands::value::{number, string, without_nulls};

const TOOLS: [&str; 11] = ["pen", "pen2", "pen3", "pen4", "pen5", "pen6", "pen7", "text1", "eraser", "bg", "selection"];
const COPY_PIXELS: f64 = 2_097_152.0;
const PASTE_BYTES: u64 = 16 * 1024 * 1024;

impl Pen {
    /// Moves the pen to `"x,y"` (each axis absolute or `+`/`-` relative) and
    /// returns the frame pixel, which must be inside the frame.
    fn step(&mut self, value: &str, area: &Area) -> Result<(f64, f64), Unsupported> {
        if value.len() > 48 {
            return Err(Unsupported);
        }
        let pair: Vec<&str> = value.split(',').collect();
        if pair.len() != 2 {
            return Err(Unsupported);
        }
        let axis = |part: &str, previous: Option<f64>, limit: i64| -> Result<f64, Unsupported> {
            let relative = part.starts_with(['+', '-']);
            let digits = if relative { &part[1..] } else { part };
            if (relative && previous.is_none()) || !digits.bytes().all(|byte| byte.is_ascii_digit() || byte == b'.') {
                return Err(Unsupported);
            }
            let value: f64 = part.parse().map_err(|_| Unsupported)?;
            let coordinate = value + if relative { previous.unwrap_or(0.0) } else { 0.0 };
            if !(coordinate >= 0.0 && coordinate <= limit as f64 - 1.0) {
                return Err(Unsupported);
            }
            Ok(coordinate)
        };
        let vertex = (
            axis(pair[0], self.position.map(|p| p.0), area.width)?,
            axis(pair[1], self.position.map(|p| p.1), area.height)?,
        );
        self.position = Some(vertex);
        Ok(vertex)
    }
}

fn has(fields: &Map<String, Value>, key: &str) -> bool {
    fields.contains_key(key)
}

fn positive(value: &Value) -> Result<f64, Unsupported> {
    number(Some(value)).ok_or(Unsupported)
}

/// One `computer.ink` command (`fields` as sent). `Ok(false)` for an unknown
/// tool or gesture.
pub(super) fn apply(
    raw: &Map<String, Value>,
    area: Area,
    surface: &mut Surface,
    cx: &mut Context,
) -> Result<bool, Unsupported> {
    let fields = without_nulls(raw);
    let Some(tool) = string(fields.get("tool")).filter(|tool| TOOLS.contains(tool)) else { return Ok(false) };
    let gesture = match fields.get("gesture") {
        None => "stroke",
        Some(Value::String(gesture)) => gesture.as_str(),
        Some(_) => return Ok(false),
    };
    let points = fields
        .get("points")
        .and_then(Value::as_array)
        .and_then(|points| points.iter().map(Value::as_str).collect::<Option<Vec<_>>>())
        .filter(|points| points.len() <= 2048)
        .ok_or(Unsupported)?;
    if tool != "text1" && has(&fields, "text") {
        return Err(Unsupported);
    }
    if tool == "selection" {
        select(&fields, gesture, &points, area, surface, cx)?;
        return Ok(true);
    }
    if surface.tools.get("selection").is_some_and(|pen| pen.held) {
        return Err(Unsupported);
    }
    if tool == "bg" && matches!(gesture, "on" | "off") {
        if !points.is_empty()
            || has(&fields, "size")
            || has(&fields, "speed")
            || (gesture == "off" && has(&fields, "color"))
        {
            return Err(Unsupported);
        }
        surface.background = fields.get("color").map(color).transpose()?;
        surface.hide = gesture == "off";
        return Ok(true);
    }
    let mut pen = surface.tools.get(tool).cloned().unwrap_or_default();
    let start = pen.position;
    if let Some(value) = fields.get("color") {
        pen.color = Some(color(value)?);
    }
    if let Some(value) = fields.get("size") {
        let size = positive(value)?;
        if size <= 0.0 {
            return Err(Unsupported);
        }
        pen.size = Some(size);
    }
    if let Some(value) = fields.get("speed") {
        let speed = positive(value)?;
        if tool == "text1" || !(1.0..=10000.0).contains(&speed) {
            return Err(Unsupported);
        }
        pen.speed = speed;
    }
    let mut vertices = points.iter().map(|point| pen.step(point, &area)).collect::<Result<Vec<_>, _>>()?;
    match (tool, gesture) {
        ("text1", "stroke") => {
            if vertices.len() != 1 {
                return Err(Unsupported);
            }
        }
        ("text1", _) => return Ok(false),
        ("bg", "move") => {
            if vertices.is_empty() || has(&fields, "size") || has(&fields, "color") {
                return Err(Unsupported);
            }
            if !pen.held {
                surface.tools.insert(tool.to_owned(), pen);
                return Ok(true);
            }
        }
        ("bg", "down") => {
            let Some(start) = start.filter(|_| !pen.held && vertices.is_empty()) else { return Err(Unsupported) };
            vertices = vec![start];
        }
        (_, "lift") => {
            if vertices.len() > 1 {
                return Err(Unsupported);
            }
        }
        ("bg", _) => return Ok(false),
        (_, "stroke" | "hold") => {
            if vertices.is_empty() {
                return Err(Unsupported);
            }
        }
        _ => return Ok(false),
    }
    if pen.held
        && let Some(start) = start
        && !vertices.is_empty()
    {
        vertices.insert(0, start);
    }
    pen.held = matches!(gesture, "hold" | "down" | "move");
    if !vertices.is_empty() && (gesture != "lift" || vertices.len() == 2) {
        let (mut value, motion, expires) = stroke(tool, &fields, &vertices, &pen, area, cx.now)?;
        value.insert("ink".into(), json!(true));
        value.insert("erases".into(), json!(tool == "eraser"));
        if let Some(Value::Object(label)) = value.get_mut("label") {
            label.insert("background".into(), json!(surface.background));
            label.insert("hideBackground".into(), json!(surface.hide));
        }
        pen.ready = motion;
        surface.append(value, expires, 0, cx);
    }
    surface.tools.insert(tool.to_owned(), pen);
    Ok(true)
}

/// A mark, the end of its playback when that is still ahead, its expiry.
type Stroke = (Map<String, Value>, Option<f64>, f64);

/// The mark of an ink gesture, the end of its playback when that is still
/// ahead, and its desktop expiry (playback end + 6 s).
fn stroke(
    tool: &str,
    fields: &Map<String, Value>,
    vertices: &[(f64, f64)],
    pen: &Pen,
    area: Area,
    now: f64,
) -> Result<Stroke, Unsupported> {
    let Some(&last) = vertices.last() else { return Err(Unsupported) };
    if !area.valid() {
        return Err(Unsupported);
    }
    let (sx, sy) = area.scale();
    if !matches!(fields.get("style"), None | Some(Value::Object(_))) {
        return Err(Unsupported);
    }
    let mut mark = Map::new();
    if let Some(id) = fields.get("drawing_id") {
        let id = id.as_str().filter(|id| (1..=128).contains(&id.len())).ok_or(Unsupported)?;
        mark.insert("id".into(), json!(id));
    }
    let marker = tool == "bg";
    let tint = match pen.color {
        Some(tint) => tint,
        None => color(&json!(if marker { "yellow" } else { "red" }))?,
    };
    let base = if marker { [tint[0], tint[1], tint[2], tint[3].min(0.35)] } else { tint };
    if tool == "text1" {
        let text = label_text(fields.get("text"))?;
        let size = pen.size.unwrap_or(17.0) * sy;
        if !(size.is_finite() && size > 0.0) {
            return Err(Unsupported);
        }
        let (x, y) = area.map(last);
        mark.insert("shape".into(), json!("label"));
        mark.insert("at".into(), json!([x, y]));
        mark.insert("label".into(), json!({"text": text, "size": size.clamp(10.0, 48.0), "color": base}));
        mark.insert("stroke".into(), Value::Null);
        mark.insert("fill".into(), Value::Null);
        mark.insert("width".into(), json!(0.0));
        return Ok((mark, None, now + LINGER));
    }
    let wide = marker || tool == "eraser";
    let width = pen.size.unwrap_or(if wide { 16.0 } else { 3.0 });
    if width <= 0.0 {
        return Err(Unsupported);
    }
    let line = (width * sx.min(sy)).max(1.0).min(if wide { 64.0 } else { 12.0 });
    let points: Vec<(f64, f64)> = vertices.iter().map(|&vertex| area.map(vertex)).collect();
    let speed = pen.speed * sx;
    if !(speed.is_finite() && speed > 0.0) {
        return Err(Unsupported);
    }
    let begin = now.max(pen.ready.unwrap_or(now));
    let seconds: f64 = points.windows(2).map(|pair| (pair[1].0 - pair[0].0).hypot(pair[1].1 - pair[0].1) / speed).sum();
    if !seconds.is_finite() {
        return Err(Unsupported);
    }
    let end = begin + seconds;
    if points.iter().all(|point| *point == points[0]) {
        let (x, y) = points[points.len() - 1];
        mark.insert("shape".into(), json!("ellipse"));
        mark.insert("rect".into(), json!([x - line / 2.0, y - line / 2.0, line, line]));
        mark.insert("stroke".into(), Value::Null);
        mark.insert("fill".into(), json!(base));
        mark.insert("width".into(), json!(0.0));
    } else {
        mark.insert("shape".into(), json!("lines"));
        mark.insert("points".into(), Value::Array(points.iter().map(|(x, y)| json!([x, y])).collect()));
        mark.insert("stroke".into(), json!(base));
        mark.insert("fill".into(), Value::Null);
        mark.insert("width".into(), json!(line));
    }
    let playing = end > now;
    mark.insert(
        "motion".into(),
        if playing { json!({"start": begin, "end": end, "speed": speed}) } else { Value::Null },
    );
    Ok((mark, playing.then_some(end), end + LINGER))
}

/// The lasso: `stroke`/`hold`/`lift` build a closed selection in surface
/// points; `copy` and `cut` hand the host a clip to rasterise (`cut` also
/// erases it); `paste` draws the copy at a point or where it came from.
fn select(
    fields: &Map<String, Value>,
    gesture: &str,
    points: &[&str],
    area: Area,
    surface: &mut Surface,
    cx: &mut Context,
) -> Result<(), Unsupported> {
    if ["color", "size", "speed"].iter().any(|key| has(fields, key))
        || !area.valid()
        || surface.tools.iter().any(|(name, pen)| name != "selection" && pen.held)
    {
        return Err(Unsupported);
    }
    let (width, height) = (area.bounds_width, area.bounds_height);
    let mut pen = surface.tools.get("selection").cloned().unwrap_or_default();
    let vertices = points
        .iter()
        .map(|point| pen.step(point, &area).map(|vertex| area.map(vertex)))
        .collect::<Result<Vec<_>, _>>()?;
    match gesture {
        "stroke" | "hold" | "lift" => {
            let ready = if gesture == "lift" { pen.held && vertices.len() <= 1 } else { !vertices.is_empty() };
            if !ready {
                return Err(Unsupported);
            }
            let mut polygon = if pen.held { surface.selection.clone() } else { Vec::new() };
            polygon.extend(vertices);
            pen.held = gesture == "hold";
            if polygon.len() > 2048 || !(pen.held || (polygon.len() >= 4 && polygon.first() == polygon.last())) {
                return Err(Unsupported);
            }
            surface.selection = polygon;
            surface.selection_effect(cx);
        }
        "copy" | "cut" => {
            if pen.held || !vertices.is_empty() || surface.selection.is_empty() {
                return Err(Unsupported);
            }
            let fold = |pick: fn(&(f64, f64)) -> f64, min: bool| {
                surface.selection.iter().map(pick).fold(if min { f64::INFINITY } else { f64::NEG_INFINITY }, |a, b| {
                    if min { a.min(b) } else { a.max(b) }
                })
            };
            let (left, top) = (fold(|p| p.0, true), fold(|p| p.1, true));
            let (right, bottom) = (fold(|p| p.0, false), fold(|p| p.1, false));
            if right <= left || bottom <= top {
                return Err(Unsupported);
            }
            let (x, y) = (left.floor(), top.floor());
            let (w, h) = (right.ceil() - x, bottom.ceil() - y);
            if w * h > COPY_PIXELS {
                return Err(Unsupported);
            }
            *cx.serial += 1;
            let key = *cx.serial;
            let clip: Vec<Value> = surface.selection.iter().map(|(x, y)| json!([x, y])).collect();
            cx.out.effects.push(json!({"op": "copy", "surface": cx.target, "copy": key, "rect": [x, y, w, h],
                                       "clip": clip}));
            if gesture == "cut" {
                let mut erase = Map::new();
                erase.insert("shape".into(), json!("polygon"));
                erase.insert("points".into(), Value::Array(clip));
                erase.insert("stroke".into(), Value::Null);
                erase.insert("fill".into(), json!([0.0, 0.0, 0.0, 1.0]));
                erase.insert("width".into(), json!(0.0));
                erase.insert("ink".into(), json!(true));
                erase.insert("erases".into(), json!(true));
                surface.append(erase, cx.now + LINGER, 0, cx);
            }
            surface.copy = Some(Copy { key, origin: (x, y), size: (w, h), bytes: (w * h * 4.0) as u64 });
            surface.selection.clear();
            surface.selection_effect(cx);
        }
        "paste" => {
            let Some(copy) = surface.copy.clone().filter(|_| !pen.held && vertices.len() <= 1) else {
                return Err(Unsupported);
            };
            let (x, y) = vertices.first().copied().unwrap_or(copy.origin);
            let (w, h) = copy.size;
            if !(x < width && y < height && x + w > 0.0 && y + h > 0.0) {
                return Err(Unsupported);
            }
            let pasted: u64 = surface.marks.iter().map(|mark| mark.image).sum();
            if pasted + copy.bytes > PASTE_BYTES {
                return Err(Unsupported);
            }
            let mut image = Map::new();
            image.insert("shape".into(), json!("image"));
            image.insert("rect".into(), json!([x, y, w, h]));
            image.insert("copy".into(), json!(copy.key));
            image.insert("stroke".into(), Value::Null);
            image.insert("fill".into(), Value::Null);
            image.insert("width".into(), json!(0.0));
            image.insert("ink".into(), json!(true));
            surface.append(image, cx.now + LINGER, copy.bytes, cx);
            surface.selection.clear();
            surface.selection_effect(cx);
        }
        _ => return Err(Unsupported),
    }
    surface.tools.insert("selection".into(), pen);
    Ok(())
}
