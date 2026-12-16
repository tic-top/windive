//! Drafts of text and ink the server streams with `begin`/`delta` before the
//! command is `ready`; shown as a preview, never executed. Ported from
//! `RealtimePreview` (Sources/OpenSkydive/RealtimePreview.swift); the original
//! decodes `command_type`, `preview` and `append` the same way.

use serde_json::{Value, json};

use super::value::{Object, integer, is_control, number, string, without_nulls};

const PENS: [&str; 8] = ["pen", "pen2", "pen3", "pen4", "pen5", "pen6", "pen7", "text1"];
const BYTE_LIMIT: usize = 65_536;

#[derive(Clone, Debug, PartialEq)]
pub struct Preview {
    pub id: String,
    pub tool: Option<String>,
    pub color: Option<String>,
    pub size: f64,
    pub at: Option<(f64, f64)>,
    pub text: String,
    pub points: Vec<(f64, f64)>,
    bytes: usize,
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

fn axis(part: &str) -> Option<f64> {
    if !part.bytes().all(|byte| byte.is_ascii_digit() || byte == b'.') {
        return None;
    }
    part.parse::<f64>().ok().filter(|value| value.is_finite() && *value >= 0.0)
}

impl Preview {
    pub fn is_ink(&self) -> bool {
        self.tool.is_some()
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
            tool: None,
            color: None,
            size: 15.0,
            at: None,
            text: String::new(),
            points: Vec::new(),
            bytes: 0,
        };
        if kind == Some("computer.ink") {
            let preview = preview?;
            let tool = string(preview.get("tool")).filter(|tool| PENS.contains(tool))?;
            if string(preview.get("gesture").or(Some(&json!("stroke")))) != Some("stroke")
                || preview.contains_key("canvas_id")
            {
                return None;
            }
            let seed = preview.get("points")?.as_array()?;
            draft.tool = Some(tool.to_owned());
            draft.color = color_name(preview.get("color"));
            draft.size = match preview.get("size") {
                Some(raw) => number(Some(raw)).filter(|size| *size > 0.0)?,
                None if tool == "text1" => 17.0,
                None => 3.0,
            };
            if !draft.append_points(seed) {
                return None;
            }
            if let Some(initial) = preview.get("text")
                && (tool != "text1" || !draft.append_text(string(Some(initial))?))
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
            Some("text") if !self.is_ink() || self.tool.as_deref() == Some("text1") => {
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
        let Some(values) = values.iter().map(Value::as_str).collect::<Option<Vec<_>>>() else { return false };
        let capacity: usize = if self.tool.as_deref() == Some("text1") { 1 } else { 2048 };
        if values.len() > capacity.saturating_sub(self.points.len()) {
            return false;
        }
        for value in values {
            if value.len() > 48 || value.len() > BYTE_LIMIT - self.bytes {
                return false;
            }
            let pair: Vec<&str> = value.split(',').collect();
            let [x, y] = pair[..] else { return false };
            let (Some(x), Some(y)) = (axis(x), axis(y)) else { return false };
            self.bytes += value.len();
            self.points.push((x, y));
        }
        true
    }

    pub fn to_json(&self) -> Value {
        json!({
            "id": self.id,
            "tool": self.tool,
            "color": self.color,
            "size": self.size,
            "at": self.at.map(|(x, y)| [x, y]),
            "text": self.text,
            "points": self.points.iter().map(|(x, y)| [x, y]).collect::<Vec<_>>(),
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
                .then_some(((x + 0.5) * scale_x, (y + 0.5) * scale_y))
        };
        if self.is_ink() && self.tool.as_deref() != Some("text1") {
            if self.points.is_empty() {
                return None;
            }
            let projected: Vec<_> = self.points.iter().copied().map(project).collect::<Option<_>>()?;
            return Some(Mark {
                points: projected,
                text: None,
                color: self.color.clone(),
                size: (self.size * scale_x.min(scale_y)).clamp(1.0, 12.0),
            });
        }
        if self.text.is_empty() {
            return None;
        }
        let anchor = match self.at.or_else(|| self.points.first().copied()) {
            Some(point) => project(point)?,
            None => {
                if self.is_ink() || bh <= (row + 1) as f64 * 36.0 {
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
            if !preview.is_ink() && preview.at.is_none() {
                row += 1;
            }
            Some(mark)
        })
        .collect()
}
