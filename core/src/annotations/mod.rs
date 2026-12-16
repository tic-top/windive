//! Annotation marks: what `computer.label`, `.box`, `.fill`, `.rect`,
//! `.platter`, `.line`, `.circle`, `.arc` and `.polyline` draw
//! (`RealtimeAnnotations.mark` in Swift, `RealtimeAnnotations.Draw` in C#).
//! The core validates the command and returns a neutral mark in
//! screen-local points; the hosts build a CGPath or a GDI+ path from it.
//!
//! Mapping: a frame pixel `p` becomes `(p + 0.5) · scale` per axis, with
//! `scale = display bounds / frame pixels` (both hosts' convention). Lengths
//! scale by the same factor; colours are `[r, g, b, a]` in 0…1 (sRGB).

pub mod api;
pub mod board;
mod ink;

use serde_json::{Map, Value, json};

use crate::commands::value::{integer, number, string};

/// Why a drawing command was refused (`unsupported` on both hosts).
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct Unsupported;

/// The drawing area: frame pixels and the display size in points or pixels.
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Area {
    pub width: i64,
    pub height: i64,
    pub bounds_width: f64,
    pub bounds_height: f64,
}

impl Area {
    fn scale(&self) -> (f64, f64) {
        (self.bounds_width / self.width as f64, self.bounds_height / self.height as f64)
    }

    fn map(&self, (x, y): (f64, f64)) -> (f64, f64) {
        let (sx, sy) = self.scale();
        ((x + 0.5) * sx, (y + 0.5) * sy)
    }

    fn valid(&self) -> bool {
        self.width > 0
            && self.height > 0
            && self.bounds_width > 0.0
            && self.bounds_height > 0.0
            && self.bounds_width.is_finite()
            && self.bounds_height.is_finite()
    }
}

const PALETTE: [(&str, &str); 11] = [
    ("red", "FF3B30"),
    ("orange", "FF9500"),
    ("yellow", "FFCC00"),
    ("green", "34C759"),
    ("blue", "007AFF"),
    ("purple", "AF52DE"),
    ("pink", "FF2D55"),
    ("cyan", "00FFFF"),
    ("black", "000000"),
    ("white", "FFFFFF"),
    ("gray", "808080"),
];

/// A palette name or `#RRGGBB[AA]` (`RealtimeAnnotations.color`).
pub fn color(value: &Value) -> Result<[f64; 4], Unsupported> {
    let name = value.as_str().filter(|name| name.len() <= 16).ok_or(Unsupported)?;
    let lower = name.to_lowercase();
    let hex = match name.strip_prefix('#') {
        Some(hex) => hex.to_owned(),
        None => PALETTE.iter().find(|(key, _)| *key == lower).map_or(String::new(), |(_, hex)| (*hex).to_owned()),
    };
    if !matches!(hex.len(), 6 | 8) || !hex.bytes().all(|byte| byte.is_ascii_hexdigit()) {
        return Err(Unsupported);
    }
    let full = if hex.len() == 6 { format!("{hex}FF") } else { hex };
    let rgba = u32::from_str_radix(&full, 16).map_err(|_| Unsupported)?;
    let channel = |shift: u32| f64::from((rgba >> shift) & 255) / 255.0;
    Ok([channel(24), channel(16), channel(8), channel(0)])
}

fn present<'a>(fields: &'a Map<String, Value>, key: &str) -> Option<&'a Value> {
    fields.get(key).filter(|value| !value.is_null())
}

fn real(value: Option<&Value>) -> Result<f64, Unsupported> {
    number(value).filter(|value| value.is_finite()).ok_or(Unsupported)
}

fn whole(value: Option<&Value>) -> Result<i64, Unsupported> {
    real(value)?;
    integer(value).ok_or(Unsupported)
}

/// Text for a label: at most 1024 bytes, not blank, no control or line
/// separator characters.
pub fn label_text(value: Option<&Value>) -> Result<&str, Unsupported> {
    let text = string(value).filter(|text| text.len() <= 1024).ok_or(Unsupported)?;
    if text.trim().is_empty() || text.chars().any(|c| c.is_control() || matches!(c, '\u{2028}' | '\u{2029}' | '\u{85}')) {
        return Err(Unsupported);
    }
    Ok(text)
}

/// Point size of a label `text_style` (17 for unknown names).
pub fn text_size(name: &str) -> f64 {
    match name.to_lowercase().as_str() {
        "largetitle" => 34.0,
        "title1" => 28.0,
        "title2" => 22.0,
        "title3" => 20.0,
        "callout" => 16.0,
        "subheadline" => 15.0,
        "footnote" => 13.0,
        "caption1" => 12.0,
        "caption2" => 11.0,
        _ => 17.0,
    }
}

/// The neutral mark of a shape or label command, `Ok(None)` for other types.
pub fn mark(kind: &str, fields: &Map<String, Value>, area: Area) -> Result<Option<Value>, Unsupported> {
    let point = |value: Option<&Value>| -> Result<(f64, f64), Unsupported> {
        let pair = value.and_then(Value::as_array).filter(|pair| pair.len() == 2).ok_or(Unsupported)?;
        let (x, y) = (whole(pair.first())?, whole(pair.get(1))?);
        if !(0..area.width).contains(&x) || !(0..area.height).contains(&y) {
            return Err(Unsupported);
        }
        Ok((x as f64, y as f64))
    };
    let shapes = ["computer.box", "computer.fill", "computer.rect", "computer.platter", "computer.line"];
    let known = shapes.contains(&kind)
        || matches!(kind, "computer.label" | "computer.circle" | "computer.arc" | "computer.polyline");
    if !known {
        return Ok(None);
    }
    let mut shape = Map::new();
    let mut closed = false;
    let (sx, sy) = area.scale();
    let mapped = |p: (f64, f64)| -> Value {
        let (x, y) = area.map(p);
        json!([x, y])
    };
    match kind {
        "computer.label" => {
            shape.insert("shape".into(), json!("label"));
            shape.insert("at".into(), mapped(point(present(fields, "at"))?));
        }
        "computer.circle" | "computer.arc" => {
            let (cx, cy) = point(present(fields, "center"))?;
            let radius = whole(present(fields, "radius"))? as f64;
            if !(radius > 0.0
                && cx >= radius
                && cy >= radius
                && cx + radius < area.width as f64
                && cy + radius < area.height as f64)
            {
                return Err(Unsupported);
            }
            let (x, y) = area.map((cx - radius, cy - radius));
            let rect = json!([x, y, 2.0 * radius * sx, 2.0 * radius * sy]);
            if kind == "computer.circle" {
                shape.insert("shape".into(), json!("ellipse"));
                shape.insert("rect".into(), rect);
                closed = true;
            } else {
                let start = whole(present(fields, "start_degrees"))? % 360;
                let end = whole(present(fields, "end_degrees"))? % 360;
                if start == end {
                    return Err(Unsupported);
                }
                let sweep = ((end - start) % 360 + 360) % 360;
                shape.insert("shape".into(), json!("arc"));
                shape.insert("rect".into(), rect);
                shape.insert("center".into(), mapped((cx, cy)));
                shape.insert("radius".into(), json!([radius * sx, radius * sy]));
                shape.insert("startDegrees".into(), json!(start));
                shape.insert("endDegrees".into(), json!(end));
                shape.insert("sweepDegrees".into(), json!(sweep));
            }
        }
        "computer.polyline" => {
            let points = present(fields, "points")
                .and_then(Value::as_array)
                .filter(|points| (2..=64).contains(&points.len()))
                .ok_or(Unsupported)?;
            let vertices = points.iter().map(|value| point(Some(value))).collect::<Result<Vec<_>, _>>()?;
            if vertices.iter().all(|vertex| *vertex == vertices[0]) {
                return Err(Unsupported);
            }
            shape.insert("shape".into(), json!("lines"));
            shape.insert("points".into(), Value::Array(vertices.into_iter().map(mapped).collect()));
        }
        _ => {
            let from = point(present(fields, "from"))?;
            let to = point(present(fields, "to"))?;
            if kind == "computer.line" {
                if from == to {
                    return Err(Unsupported);
                }
                shape.insert("shape".into(), json!("lines"));
                shape.insert("points".into(), json!([mapped(from), mapped(to)]));
            } else {
                if !(from.0 < to.0 && from.1 < to.1) {
                    return Err(Unsupported);
                }
                let (width, height) = (to.0 - from.0, to.1 - from.1);
                let (x, y) = area.map(from);
                shape.insert("rect".into(), json!([x, y, width * sx, height * sy]));
                if kind == "computer.platter" {
                    let radius = match present(fields, "radius") {
                        None => 12.0,
                        value => real(value)?,
                    };
                    if radius < 0.0 {
                        return Err(Unsupported);
                    }
                    let corner = radius.min(width / 2.0).min(height / 2.0);
                    shape.insert("shape".into(), json!("roundedRect"));
                    shape.insert("corner".into(), json!([corner * sx, corner * sy]));
                } else {
                    shape.insert("shape".into(), json!("rect"));
                }
                closed = true;
            }
        }
    }
    if !area.valid() {
        return Err(Unsupported);
    }
    let style = match present(fields, "style") {
        None => Map::new(),
        Some(Value::Object(style)) => style.iter().filter(|(_, v)| !v.is_null()).map(|(k, v)| (k.clone(), v.clone())).collect(),
        Some(_) => return Err(Unsupported),
    };
    if let Some(id) = present(fields, "drawing_id") {
        let id = id.as_str().filter(|id| (1..=128).contains(&id.len())).ok_or(Unsupported)?;
        shape.insert("id".into(), json!(id));
    }
    if kind == "computer.label" {
        let name = match style.get("color") {
            None => "black",
            Some(value) => value.as_str().filter(|name| name.len() <= 32).ok_or(Unsupported)?,
        };
        let tint = color(&json!(name)).unwrap_or([0.0, 0.0, 0.0, 1.0]);
        let text = label_text(present(fields, "text"))?;
        let size = match style.get("text_style") {
            None => 17.0,
            Some(value) => text_size(value.as_str().filter(|name| name.len() <= 32).ok_or(Unsupported)?),
        };
        shape.insert("label".into(), json!({"text": text, "size": size.clamp(10.0, 48.0), "color": tint}));
        shape.insert("stroke".into(), Value::Null);
        shape.insert("fill".into(), Value::Null);
        shape.insert("width".into(), json!(0.0));
        return Ok(Some(Value::Object(shape)));
    }
    let base = color(style.get("color").unwrap_or(&json!("red")))?;
    let width = match style.get("width") {
        None => 3.0,
        value => real(value)?,
    };
    if width <= 0.0 {
        return Err(Unsupported);
    }
    let filled = matches!(kind, "computer.fill" | "computer.platter");
    let stroke = match style.get("stroke") {
        Some(value) => Some(color(value)?),
        None => (!filled).then_some(base),
    };
    let fill = match style.get("fill") {
        Some(value) => Some(color(value)?),
        None => filled.then_some(base),
    };
    let fill = fill.filter(|_| closed).map(|[r, g, b, a]| [r, g, b, a.min(0.3)]);
    shape.insert("stroke".into(), json!(stroke));
    shape.insert("fill".into(), json!(fill));
    shape.insert("width".into(), json!((width * sx.min(sy)).clamp(1.0, 12.0)));
    Ok(Some(Value::Object(shape)))
}
