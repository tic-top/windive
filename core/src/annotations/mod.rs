//! Annotation marks: what `computer.label`, `.box`, `.fill`, `.rect`,
//! `.platter`, `.line`, `.circle`, `.arc` and `.polyline` draw
//! (`RealtimeAnnotations.mark` in Swift, `RealtimeAnnotations.Draw` in C#).
//! The core validates the command and returns a neutral mark in
//! screen-local points; the hosts build a CGPath or a GDI+ path from it.

pub mod api;
pub mod avoidance;
pub mod backing;
pub mod board;
pub mod closing;
pub mod cursor;
mod cursor_api;
pub mod direction;
mod exposure;
mod flight;
mod draft;
mod ink;
mod layers;
pub mod marker;
pub mod motion;
mod pacing;
pub mod pen;
pub mod platter;
mod selection;
pub mod stroke;
pub mod tuning;
pub mod windows;
mod writer;

pub use layers::{Plan, Step};

use serde_json::{Map, Value, json};
use unicode_segmentation::UnicodeSegmentation;

use crate::commands::value::{integer, number, string};

const DEFAULT_STROKE: f64 = 2.0;
const PLATTER_TINT: f64 = 0.3;
const PLAIN_PLATTER: [f64; 4] = [1.0, 1.0, 1.0, 0.8];
const DARK_PLATTER: [f64; 4] = [0.12, 0.12, 0.12, 0.8];

fn numbers(value: &Value) -> Option<[f64; 4]> {
    let values: Vec<f64> = value.as_array()?.iter().filter_map(Value::as_f64).collect();
    values.try_into().ok()
}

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
    pub density: f64,
}

impl Area {
    fn scale(&self) -> (f64, f64) {
        (self.bounds_width / self.width as f64, self.bounds_height / self.height as f64)
    }

    fn map(&self, (x, y): (f64, f64)) -> (f64, f64) {
        let (sx, sy) = self.scale();
        (x * sx, y * sy)
    }

    fn valid(&self) -> bool {
        self.width > 0
            && self.height > 0
            && self.bounds_width > 0.0
            && self.bounds_height > 0.0
            && self.bounds_width.is_finite()
            && self.bounds_height.is_finite()
            && (0.25..=8.0).contains(&self.density)
    }
}

pub const ANTS: crate::ffi_ink_selection::Ants =
    crate::ffi_ink_selection::Ants { width: 1.0, dash: 4.0, shift: -8.0, seconds: 0.5 };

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
    if text.trim().is_empty() || text.chars().any(|c| c.is_control() || matches!(c, '\u{2028}' | '\u{2029}' | '\u{85}'))
    {
        return Err(Unsupported);
    }
    Ok(text)
}

pub const NOTE_CHARACTERS: usize = 4096;

pub fn note_text(value: Option<&Value>) -> Result<&str, Unsupported> {
    let text = string(value).filter(|text| text.graphemes(true).count() <= NOTE_CHARACTERS).ok_or(Unsupported)?;
    if text.trim().is_empty() || text.chars().any(|c| c.is_control() && c != '\n') {
        return Err(Unsupported);
    }
    Ok(text)
}

const BODY: (f64, &str, &str) = (13.0, "regular", "semibold");

pub fn text_style(name: &str) -> (f64, &'static str, &'static str) {
    match name.to_lowercase().as_str() {
        "largetitle" => (26.0, "regular", "bold"),
        "title1" => (22.0, "regular", "bold"),
        "title2" => (17.0, "regular", "bold"),
        "title3" => (15.0, "regular", "semibold"),
        "headline" => (13.0, "bold", "heavy"),
        "callout" => (12.0, "regular", "semibold"),
        "subheadline" => (11.0, "regular", "semibold"),
        "footnote" => (10.0, "regular", "semibold"),
        "caption1" => (10.0, "regular", "medium"),
        "caption2" => (10.0, "medium", "semibold"),
        _ => BODY,
    }
}

const ICON_START: &str = "[[sf:";
const ICON_END: &str = "]]";
const GLYPHS: [(&str, &str); 20] = [
    ("checkmark", "\u{2713}"),
    ("checkmark.circle", "\u{2714}"),
    ("checkmark.circle.fill", "\u{2714}"),
    ("xmark", "\u{2715}"),
    ("xmark.circle", "\u{2716}"),
    ("xmark.circle.fill", "\u{2716}"),
    ("arrow.right", "\u{2192}"),
    ("arrow.left", "\u{2190}"),
    ("arrow.up", "\u{2191}"),
    ("arrow.down", "\u{2193}"),
    ("star", "\u{2606}"),
    ("star.fill", "\u{2605}"),
    ("heart", "\u{2661}"),
    ("heart.fill", "\u{2665}"),
    ("exclamationmark.triangle", "\u{26A0}"),
    ("exclamationmark.triangle.fill", "\u{26A0}"),
    ("info.circle", "\u{2139}"),
    ("plus", "+"),
    ("minus", "\u{2212}"),
    ("gearshape", "\u{2699}"),
];

pub fn icons(text: &str) -> (Vec<(usize, usize, &str)>, String) {
    let (mut found, mut plain, mut from) = (Vec::new(), String::new(), 0);
    while let Some(start) = text[from..].find(ICON_START).map(|start| start + from) {
        let name_from = start + ICON_START.len();
        let name = |c: char| c.is_ascii_alphanumeric() || matches!(c, '.' | '-');
        let end = text[name_from..].find(|c| !name(c)).map_or(text.len(), |end| end + name_from);
        if end == name_from || !text[end..].starts_with(ICON_END) {
            plain.push_str(&text[from..name_from]);
            from = name_from;
            continue;
        }
        let (symbol, next) = (&text[name_from..end], end + ICON_END.len());
        let units = |part: &str| part.encode_utf16().count();
        found.push((units(&text[..start]), units(&text[start..next]), symbol));
        plain.push_str(&text[from..start]);
        let glyph = GLYPHS.iter().find(|(known, _)| *known == symbol);
        plain.push_str(glyph.map_or(&text[start..next], |(_, glyph)| *glyph));
        from = next;
    }
    plain.push_str(&text[from..]);
    (found, plain)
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
        Some(Value::Object(style)) => {
            style.iter().filter(|(_, v)| !v.is_null()).map(|(k, v)| (k.clone(), v.clone())).collect()
        }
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
        let (preferred, plain_weight, emphasized) = match style.get("text_style") {
            None => BODY,
            Some(value) => text_style(value.as_str().filter(|name| name.len() <= 32).ok_or(Unsupported)?),
        };
        let size = match style.get("size") {
            None => preferred * area.density,
            value => (real(value)? * sx.min(sy)).max(1.0),
        };
        if style.contains_key("size") && real(style.get("size"))? <= 0.0 {
            return Err(Unsupported);
        }
        let weight = if style.get("emphasized") == Some(&Value::Bool(true)) { emphasized } else { plain_weight };
        let mut label = Map::new();
        label.insert("text".into(), json!(text));
        label.insert("size".into(), json!(size));
        label.insert("weight".into(), json!(weight));
        label.insert("color".into(), json!(tint));
        if let Some(font) = style.get("font") {
            let quoted = |c: char| c.is_control() || matches!(c, '"' | ':');
            let font = font.as_str().filter(|font| (1..=128).contains(&font.len()) && !font.contains(quoted));
            label.insert("font".into(), json!(font.ok_or(Unsupported)?));
        }
        let (icons, plain) = icons(text);
        if !icons.is_empty() {
            let icons: Vec<Value> = icons.iter().map(|(start, length, name)| json!([start, length, name])).collect();
            label.insert("icons".into(), json!(icons));
            label.insert("plain".into(), json!(plain));
        }
        shape.insert("label".into(), Value::Object(label));
        shape.insert("stroke".into(), Value::Null);
        shape.insert("fill".into(), Value::Null);
        shape.insert("width".into(), json!(0.0));
        return Ok(Some(Value::Object(shape)));
    }
    let base = color(style.get("color").unwrap_or(&json!("red")))?;
    let width = match style.get("width") {
        None => DEFAULT_STROKE * area.density,
        value => real(value)? * sx.min(sy),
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
    let mut fill = fill.filter(|_| closed);
    if kind == "computer.platter" {
        let tint = ["fill", "color"].iter().find_map(|key| style.get(*key)).map(color).transpose()?;
        shape.insert("tint".into(), json!(tint));
        fill = Some(tint.map_or(PLAIN_PLATTER, |[r, g, b, a]| [r, g, b, a.min(PLATTER_TINT)]));
    }
    if stroke.is_some()
        && matches!(kind, "computer.box" | "computer.fill" | "computer.rect" | "computer.circle")
        && let Some([x, y, wide, high]) = shape.get("rect").and_then(numbers)
    {
        let inset = (width / 2.0).min(wide.min(high) / 2.0);
        shape.insert("rect".into(), json!([x + inset, y + inset, wide - 2.0 * inset, high - 2.0 * inset]));
    }
    shape.insert("stroke".into(), json!(stroke));
    shape.insert("fill".into(), json!(fill));
    shape.insert("width".into(), json!(width));
    Ok(Some(Value::Object(shape)))
}
