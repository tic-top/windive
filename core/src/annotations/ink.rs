//! `computer.ink`: pens with a position, colour, size and speed per tool,
//! strokes that play back at the pen speed, the marker (`bg`), the eraser,
//! text notes (`text1`) and the lasso selection with copy, cut and paste
//! (`RealtimeAnnotations.apply`, `.select` and `.mark` in Swift). Points are
//! `"x,y"` strings in frame pixels; `+n`/`-n` are relative to the pen.

use serde_json::{Map, Value, json};
use unicode_segmentation::UnicodeSegmentation;

use super::backing::Backing;
use super::board::{Context, Mark, Motion, Pen, Surface};
use super::motion::{distance, smooth};
use super::pacing::TRAVEL_SPEED;
use super::stroke::Stroke;
use super::tuning::TOOLS;
use super::{Area, Unsupported, color, note_text, selection};
use crate::commands::value::{number, string, without_nulls};

pub(super) const TEXT: &str = "text1";
const PEN_WIDTH: f64 = 8.36;
const WIDE_WIDTH: f64 = 30.0;
const TEXT_SIZE: f64 = 18.0;
const LINE_WIDTH: std::ops::RangeInclusive<f64> = 0.5..=16384.0;
const TEXT_POINTS: std::ops::RangeInclusive<f64> = 1.0..=1024.0;
const MARKER_ALPHA: f64 = 0.6;
const MARKER_ALPHA_LIMIT: f64 = 0.8;
const BLOCK_REACH: f64 = 0.45;
const LINE_HEIGHT: f64 = 1.08;
const COLUMN: f64 = 4.0;

pub(super) fn inside(coordinate: f64, limit: i64) -> f64 {
    coordinate.clamp(0.0, (limit as f64).next_down())
}

type Drawn = (Map<String, Value>, Motion, Option<Stroke>);

impl Pen {
    /// Moves the pen to `"x,y"` (each axis absolute or `+`/`-` relative) and
    /// returns the frame pixel, which must be inside the frame.
    pub(super) fn step(&mut self, value: &str, area: &Area, reaches_edge: bool) -> Result<(f64, f64), Unsupported> {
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
            if relative && value.is_finite() && limit > 0 {
                return Ok(inside(value + previous.unwrap_or(0.0), limit));
            }
            let end = limit as f64;
            if value < 0.0 || value > end || (value == end && !reaches_edge) {
                return Err(Unsupported);
            }
            Ok(value)
        };
        let vertex = (
            axis(pair[0], self.position.map(|p| p.0), area.width)?,
            axis(pair[1], self.position.map(|p| p.1), area.height)?,
        );
        self.position = Some(vertex);
        Ok(vertex)
    }
}

pub(super) fn has(fields: &Map<String, Value>, key: &str) -> bool {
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
    let Some(tool) = string(fields.get("tool")).and_then(|name| TOOLS.into_iter().find(|tool| *tool == name)) else {
        return Ok(false);
    };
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
    if tool != TEXT && has(&fields, "text") {
        return Err(Unsupported);
    }
    if tool == "selection" {
        selection::apply(&fields, gesture, &points, area, surface, cx)?;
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
        surface.backing = match (gesture, fields.get("color")) {
            ("off", _) => Backing::Off,
            (_, Some(value)) => Backing::Given(color(value)?),
            (_, None) => Backing::Automatic,
        };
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
        if tool == TEXT || !(1.0..=10000.0).contains(&speed) {
            return Err(Unsupported);
        }
        pen.speed = speed;
    }
    let mut vertices = points.iter().map(|point| pen.step(point, &area, tool == "eraser")).collect::<Result<Vec<_>, _>>()?;
    match (tool, gesture) {
        (TEXT, "stroke") => {
            if vertices.is_empty() && !has(&fields, "color") && !has(&fields, "size") && !has(&fields, "drawing_id") {
                extend(&fields, &mut pen, surface, cx)?;
                surface.tools.insert(tool.to_owned(), pen);
                return Ok(true);
            }
            if vertices.len() != 1 {
                return Err(Unsupported);
            }
        }
        (TEXT, _) => return Ok(false),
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
    let continues = pen.held;
    if !continues {
        pen.tangent = None;
    }
    if continues
        && let Some(start) = start
        && !vertices.is_empty()
    {
        vertices.insert(0, start);
    }
    pen.held = matches!(gesture, "hold" | "down" | "move");
    if !vertices.is_empty() && (gesture != "lift" || vertices.len() == 2) {
        if !continues && surface.full() {
            surface.tools.clear();
            return Err(Unsupported);
        }
        let (mut value, mut motion, stroke) = stroke(tool, &fields, &vertices, &pen, area, cx)?;
        surface.deselect(cx);
        value.insert("ink".into(), json!(true));
        value.insert("erases".into(), json!(tool == "eraser"));
        if let Some(Value::Object(label)) = value.get_mut("label") {
            surface.backing.dress(label, pen.color.is_some(), &cx.palette);
            let after = label_above(&value, pen.label, surface);
            value.insert("after".into(), json!(after));
        }
        if let Some(start) = start
            && stroke.is_some()
        {
            let travel = distance(area.map(start), area.map(vertices[0]));
            motion.travel = travel / (TRAVEL_SPEED * area.scale().0 * cx.tuning.speed);
        }
        let key = surface.append(value, Some(motion), 0, cx);
        if let Some(mut stroke) = stroke {
            pen.tangent = stroke.path.tangent;
            stroke.continues = continues;
            surface.paint(key, stroke);
        }
        if tool == TEXT {
            pen.label = Some(key);
        }
    }
    if continues && !pen.held {
        surface.lift(tool);
    }
    surface.tools.insert(tool.to_owned(), pen);
    Ok(true)
}

fn label_above(value: &Map<String, Value>, last: Option<u64>, surface: &Surface) -> Option<u64> {
    let id = value.get("id").and_then(Value::as_str);
    let (replaced, kept): (Vec<&Mark>, Vec<&Mark>) =
        surface.marks.iter().partition(|mark| id.is_some() && mark.id.as_deref() == id);
    let candidates = last.into_iter().chain(replaced.iter().filter_map(|mark| mark.after));
    candidates.into_iter().find(|key| {
        kept.iter().any(|mark| mark.key == *key && follows(&mark.value, value, surface.regions.displacement(*key)))
    })
}

pub(super) fn follows(above: &Map<String, Value>, below: &Map<String, Value>, moved: (f64, f64)) -> bool {
    let place = |mark: &Map<String, Value>| {
        let (at, label) = (mark.get("at")?, mark.get("label")?);
        label.get("width")?;
        Some((at.get(0)?.as_f64()?, at.get(1)?.as_f64()?, label.get("size")?.as_f64()?))
    };
    let (Some((ax, ay, above)), Some((bx, by, below))) = (place(above), place(below)) else { return false };
    let (ax, ay) = (ax + moved.0, ay + moved.1);
    let gap = by - ay;
    gap > 0.0 && gap < above + BLOCK_REACH * (above + below) && (bx - ax).abs() <= BLOCK_REACH * above.min(below)
}

pub(super) fn written<'a>(pen: &Pen, surface: &'a Surface) -> Option<&'a str> {
    let label = pen.label?;
    surface.marks.iter().find(|mark| mark.key == label)?.value["label"]["text"].as_str()
}

fn extend(
    fields: &Map<String, Value>,
    pen: &mut Pen,
    surface: &mut Surface,
    cx: &mut Context,
) -> Result<(), Unsupported> {
    let before = written(pen, surface).ok_or(Unsupported)?;
    let whole = format!("{before}{}", fields.get("text").and_then(Value::as_str).ok_or(Unsupported)?);
    rewrite(&whole, pen, surface, cx)
}

pub(super) fn rewrite(
    whole: &str,
    pen: &mut Pen,
    surface: &mut Surface,
    cx: &mut Context,
) -> Result<(), Unsupported> {
    let label = pen.label.ok_or(Unsupported)?;
    let previous = surface.marks.iter().position(|mark| mark.key == label).ok_or(Unsupported)?;
    let mut value = surface.marks[previous].value.clone();
    let before = value["label"]["text"].as_str().ok_or(Unsupported)?;
    let text = note_text(Some(&json!(whole)))?.to_owned();
    if text == before {
        return Ok(());
    }
    let written = surface.marks[previous].motion.map_or(before.graphemes(true).count(), |motion| motion.drawn as usize);
    let motion = Motion::text(TEXT, written, text.graphemes(true).count());
    value["label"]["text"] = json!(text);
    let (dx, dy) = surface.regions.displacement(label);
    if let Some([x, y]) = value["at"].as_array_mut().map(Vec::as_mut_slice) {
        *x = json!(x.as_f64().ok_or(Unsupported)? + dx);
        *y = json!(y.as_f64().ok_or(Unsupported)? + dy);
    }
    pen.label = Some(surface.replace(Some(label), value, Some(motion), 0, cx));
    Ok(())
}

fn stroke(
    tool: &'static str,
    fields: &Map<String, Value>,
    vertices: &[(f64, f64)],
    pen: &Pen,
    area: Area,
    cx: &Context,
) -> Result<Drawn, Unsupported> {
    let palette = cx.palette;
    let Some(&last) = vertices.last() else { return Err(Unsupported) };
    if !area.valid() {
        return Err(Unsupported);
    }
    let (sx, _) = area.scale();
    if !matches!(fields.get("style"), None | Some(Value::Object(_))) {
        return Err(Unsupported);
    }
    let mut mark = Map::new();
    if let Some(id) = fields.get("drawing_id") {
        let id = id.as_str().filter(|id| (1..=128).contains(&id.len())).ok_or(Unsupported)?;
        mark.insert("id".into(), json!(id));
    }
    let marker = tool == "bg";
    let base = match (tool, pen.color) {
        ("eraser", _) => [0.0, 0.0, 0.0, 1.0],
        ("bg", Some([r, g, b, a])) => [r, g, b, a.min(MARKER_ALPHA_LIMIT)],
        ("bg", None) => [palette.accent[0], palette.accent[1], palette.accent[2], MARKER_ALPHA],
        (_, Some(tint)) => tint,
        (_, None) => palette.accent,
    };
    if tool == TEXT {
        let text = note_text(fields.get("text"))?;
        let size = pen.size.unwrap_or(TEXT_SIZE) * sx;
        if !(size.is_finite() && size > 0.0) {
            return Err(Unsupported);
        }
        let (x, y) = area.map(last);
        mark.insert("shape".into(), json!("label"));
        let size = size.clamp(*TEXT_POINTS.start(), *TEXT_POINTS.end());
        let x = x.min(area.bounds_width - (COLUMN * size).min(area.bounds_width));
        mark.insert("at".into(), json!([x, y]));
        let label = json!({"text": text, "size": size, "color": base, "width": area.bounds_width - x,
                           "lineHeight": LINE_HEIGHT});
        mark.insert("label".into(), label);
        mark.insert("stroke".into(), Value::Null);
        mark.insert("fill".into(), Value::Null);
        mark.insert("width".into(), json!(0.0));
        return Ok((mark, Motion::text(tool, 0, text.graphemes(true).count()), None));
    }
    let width = pen.size.unwrap_or(if marker || tool == "eraser" { WIDE_WIDTH } else { PEN_WIDTH });
    if width <= 0.0 {
        return Err(Unsupported);
    }
    let line = (width * sx).clamp(*LINE_WIDTH.start(), *LINE_WIDTH.end());
    let points: Vec<(f64, f64)> = vertices.iter().map(|&vertex| area.map(vertex)).collect();
    let speed = pen.speed * sx;
    if !(speed.is_finite() && speed > 0.0) {
        return Err(Unsupported);
    }
    let path = smooth(&points, pen.tangent, cx.tuning.smoothing);
    if !path.length.is_finite() {
        return Err(Unsupported);
    }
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
    let mut stroke = Stroke::new(path, line, base, area.bounds_height, speed * cx.tuning.speed);
    stroke.marker = marker || tool == "eraser";
    stroke.held = pen.held;
    let motion = Motion::stroke(tool, &stroke, 0.0);
    Ok((mark, motion, Some(stroke)))
}
