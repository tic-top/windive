//! Drafts of text and ink the server streams with `begin`/`delta` before the
//! command is `ready`; shown as a preview, never executed. Ported from
//! `RealtimePreview` (Sources/OpenSkydive/RealtimePreview.swift); the original
//! decodes `command_type`, `preview` and `append` the same way.

use serde_json::{Value, json};

use super::scope::Scope;
use super::value::{Object, integer, is_control, number, string, without_nulls};
use crate::annotations::tuning::TOOLS;

const TEXT: &str = "text1";
const GESTURES: [&str; 3] = ["stroke", "hold", "move"];
const BYTE_LIMIT: usize = 65_536;

#[derive(Clone, Debug, PartialEq)]
pub struct Preview {
    pub id: String,
    ink: Option<Ink>,
    pub color: Option<String>,
    pub size: f64,
    pub at: Option<(f64, f64)>,
    pub text: String,
    kind: Option<String>,
    bytes: usize,
}

#[derive(Clone, Debug, PartialEq)]
struct Ink {
    fields: Object,
    points: Vec<Value>,
    writes: bool,
}

/// Where a preview is drawn: frame size in pixels and the display it covers.
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Frame {
    pub width: i64,
    pub height: i64,
    pub bounds: (f64, f64, f64, f64),
}

/// A preview projected onto its display (display-local coordinates).
#[derive(Clone, Debug, PartialEq)]
pub struct Mark {
    pub points: Vec<(f64, f64)>,
    pub text: Option<String>,
    pub color: Option<String>,
    pub size: f64,
}

fn color_name(value: Option<&Value>) -> Option<String> {
    string(value).filter(|name| name.len() <= 16).map(str::to_lowercase)
}

fn axis(part: &str) -> bool {
    let digits = part.strip_prefix(['+', '-']).unwrap_or(part);
    digits.bytes().all(|byte| byte.is_ascii_digit() || byte == b'.')
        && digits.parse::<f64>().is_ok_and(f64::is_finite)
}

impl Preview {
    pub fn is_ink(&self) -> bool {
        self.ink.is_some()
    }

    pub fn scope(&self) -> Scope {
        self.kind.as_deref().map_or(Scope::Keyboard, Scope::of)
    }

    pub fn begin(id: &str, begin: &Object) -> Option<Preview> {
        if id.trim().is_empty() {
            return None;
        }
        let fields = without_nulls(begin);
        let kind = string(fields.get("command_type"));
        let preview = fields.get("preview").and_then(Value::as_object).map(without_nulls);
        let mut draft = Preview {
            id: id.to_owned(),
            ink: None,
            color: None,
            size: 15.0,
            at: None,
            text: String::new(),
            kind: kind.map(str::to_owned),
            bytes: 0,
        };
        if kind == Some("computer.ink") {
            let mut preview = preview?;
            let tool = string(preview.get("tool")).filter(|tool| TOOLS.contains(tool))?;
            let gesture = string(preview.get("gesture").or(Some(&json!("stroke")))).unwrap_or_default().to_owned();
            if !GESTURES.contains(&gesture.as_str()) || preview.contains_key("canvas_id") {
                return None;
            }
            if preview.get("size").is_some_and(|size| number(Some(size)).is_none_or(|size| size <= 0.0)) {
                return None;
            }
            let writes = tool == TEXT;
            let seed = preview.remove("points")?;
            let text = preview.remove("text");
            preview.remove("drawing_id");
            draft.ink = Some(Ink { fields: preview, points: Vec::new(), writes });
            if !draft.append_points(seed.as_array()?) {
                return None;
            }
            if let Some(initial) = text
                && (!writes || !draft.append_text(string(Some(&initial))?))
            {
                return None;
            }
        } else {
            if !matches!(kind, Some("computer.text" | "computer.label") | None) {
                return None;
            }
            if let Some(preview) = &preview {
                let pair = preview.get("at").and_then(Value::as_array).filter(|pair| pair.len() == 2);
                if preview.contains_key("canvas_id") {
                    return None;
                }
                let pair = pair?;
                let x = integer(Some(&pair[0])).filter(|x| *x >= 0)?;
                let y = integer(Some(&pair[1])).filter(|y| *y >= 0)?;
                draft.at = Some((x as f64, y as f64));
            } else if kind != Some("computer.text") || fields.contains_key("preview") {
                return None;
            }
            let style = preview.as_ref().and_then(|p| p.get("style")).and_then(Value::as_object);
            draft.color = color_name(style.and_then(|s| s.get("color")));
            draft.size = match string(style.and_then(|s| s.get("text_style"))).map(str::to_lowercase).as_deref() {
                Some("largetitle" | "title1" | "title2" | "title3") => 20.0,
                Some("footnote" | "caption1" | "caption2") => 12.0,
                _ => 15.0,
            };
        }
        if fields.contains_key("append") && !draft.append(&fields) {
            return None;
        }
        Some(draft)
    }

    /// Applies a `delta`; false when the draft became invalid and must go.
    pub fn append(&mut self, update: &Object) -> bool {
        match string(update.get("field")) {
            Some("text") if self.ink.as_ref().is_none_or(|ink| ink.writes) => {
                string(update.get("append")).is_some_and(|value| self.append_text(value))
            }
            Some("points") if self.is_ink() => match update.get("append").and_then(Value::as_array) {
                Some(values) => self.append_points(values),
                None => false,
            },
            _ => true,
        }
    }

    fn append_text(&mut self, value: &str) -> bool {
        if value.len() > BYTE_LIMIT - self.bytes {
            return false;
        }
        self.bytes += value.len();
        self.text.push_str(value);
        true
    }

    fn append_points(&mut self, values: &[Value]) -> bool {
        let Some(ink) = &mut self.ink else { return false };
        let capacity: usize = if ink.writes { 1 } else { 2048 };
        if values.len() > capacity.saturating_sub(ink.points.len()) {
            return false;
        }
        for value in values {
            let Some(text) = value.as_str().filter(|text| text.len() <= 48) else { return false };
            if text.len() > BYTE_LIMIT - self.bytes || !text.split_once(',').is_some_and(|(x, y)| axis(x) && axis(y)) {
                return false;
            }
            self.bytes += text.len();
            ink.points.push(value.clone());
        }
        true
    }

    pub fn draft(&self) -> Option<Value> {
        let ink = self.ink.as_ref()?;
        let mut fields = ink.fields.clone();
        fields.insert("points".into(), Value::Array(ink.points.clone()));
        if ink.writes {
            fields.insert("text".into(), json!(self.text));
        }
        Some(Value::Object(fields))
    }

    pub fn to_json(&self) -> Value {
        json!({
            "id": self.id,
            "tool": self.ink.as_ref().and_then(|ink| ink.fields.get("tool")),
            "color": self.color,
            "size": self.size,
            "at": self.at.map(|(x, y)| [x, y]),
            "text": self.text,
            "points": self.ink.as_ref().map_or(&[][..], |ink| &ink.points),
        })
    }

    /// Projects the draft onto `frame`'s display. `row` stacks unplaced text
    /// drafts upward from the bottom-left corner.
    pub fn mark(&self, frame: &Frame, row: usize) -> Option<Mark> {
        let (bx, by, bw, bh) = frame.bounds;
        if frame.width <= 0 || frame.height <= 0 || bw <= 0.0 || bh <= 0.0
            || ![bx, by, bx + bw, by + bh].iter().all(|v| v.is_finite())
        {
            return None;
        }
        let scale_x = bw / frame.width as f64;
        let scale_y = bh / frame.height as f64;
        let project = |(x, y): (f64, f64)| {
            (x <= (frame.width - 1) as f64 && y <= (frame.height - 1) as f64)
                .then_some((x * scale_x, y * scale_y))
        };
        if self.is_ink() {
            return None;
        }
        if self.text.is_empty() {
            return None;
        }
        let anchor = match self.at {
            Some(point) => project(point)?,
            None => {
                if bh <= (row + 1) as f64 * 36.0 {
                    return None;
                }
                (16.0, bh - (row + 1) as f64 * 36.0)
            }
        };
        let visible: String = self
            .text
            .chars()
            .take(256)
            .filter(|c| !is_bidi_control(*c))
            .map(|c| if is_control(c) || is_newline(c) { ' ' } else { c })
            .collect();
        if visible.chars().all(is_horizontal_space) {
            return None;
        }
        Some(Mark { points: vec![anchor], text: Some(visible), color: self.color.clone(), size: self.size.clamp(11.0, 20.0) })
    }
}

impl Mark {
    pub fn to_json(&self) -> Value {
        json!({
            "points": self.points.iter().map(|(x, y)| [x, y]).collect::<Vec<_>>(),
            "text": self.text,
            "color": self.color,
            "size": self.size,
        })
    }
}

/// Unicode Bidi_Control.
fn is_bidi_control(c: char) -> bool {
    matches!(c, '\u{061C}' | '\u{200E}' | '\u{200F}' | '\u{202A}'..='\u{202E}' | '\u{2066}'..='\u{2069}')
}

/// Foundation `CharacterSet.newlines`.
fn is_newline(c: char) -> bool {
    matches!(c, '\u{000A}'..='\u{000D}' | '\u{0085}' | '\u{2028}' | '\u{2029}')
}

/// Foundation `CharacterSet.whitespaces`: Zs plus tab.
fn is_horizontal_space(c: char) -> bool {
    c == '\t' || (c.is_whitespace() && !is_newline(c))
}

/// Marks for every draft, in order, with unplaced text drafts stacked.
pub fn marks(previews: &[Preview], frame: &Frame) -> Vec<Mark> {
    let mut row = 0;
    previews
        .iter()
        .filter_map(|preview| {
            let mark = preview.mark(frame, row)?;
            if preview.at.is_none() {
                row += 1;
            }
            Some(mark)
        })
        .collect()
}
