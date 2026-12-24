use serde_json::{Map, Value, json};

use super::board::{Context, Surface};
use super::{Area, Unsupported, ink};
use crate::commands::value::{string, without_nulls};

const STYLE: [&str; 3] = ["color", "size", "speed"];

#[derive(Debug, Default)]
pub(super) struct Drafting {
    pub draft: Option<Draft>,
    pub halted: Option<String>,
}

impl Drafting {
    pub fn halt(&mut self) {
        if let Some(draft) = self.draft.take() {
            self.halted = Some(draft.id);
        }
    }
}

#[derive(Debug)]
pub(super) struct Draft {
    pub id: String,
    pub keys: Vec<u64>,
    pub started: bool,
    points: usize,
    before: String,
}

impl Draft {
    pub fn new(id: &str) -> Self {
        Draft { id: id.to_owned(), keys: Vec::new(), started: false, points: 0, before: String::new() }
    }

    pub fn grow(
        &mut self,
        fields: &Map<String, Value>,
        area: Area,
        surface: &mut Surface,
        cx: &mut Context,
    ) -> Result<(), Unsupported> {
        let mut fields = without_nulls(fields);
        if string(fields.get("gesture").or(Some(&json!("stroke")))) == Some("stroke")
            && !matches!(string(fields.get("tool")), Some(ink::TEXT | "bg"))
        {
            fields.insert("gesture".into(), json!("hold"));
        }
        self.play(fields, area, surface, cx)
    }

    pub fn finish(
        &mut self,
        fields: &Map<String, Value>,
        area: Area,
        surface: &mut Surface,
        cx: &mut Context,
    ) -> Result<(), Unsupported> {
        let mut fields = without_nulls(fields);
        let id = fields.remove("drawing_id");
        let drawn = fields.get("points").and_then(Value::as_array).is_some_and(|points| points.len() <= self.points);
        let strokes = string(fields.get("gesture").or(Some(&json!("stroke")))) == Some("stroke");
        if self.started && drawn && strokes && string(fields.get("tool")) != Some(ink::TEXT) {
            fields.insert("points".into(), json!([]));
            fields.insert("gesture".into(), json!("lift"));
            STYLE.iter().for_each(|key| {
                fields.remove(*key);
            });
            ink::apply(&fields, area, surface, cx)?;
        } else {
            self.play(fields, area, surface, cx)?;
        }
        match id {
            Some(id) => self.name(id.as_str().filter(|id| (1..=128).contains(&id.len())).ok_or(Unsupported)?, surface, cx),
            None => Ok(()),
        }
    }

    fn play(
        &mut self,
        mut fields: Map<String, Value>,
        area: Area,
        surface: &mut Surface,
        cx: &mut Context,
    ) -> Result<(), Unsupported> {
        let writes = string(fields.get("tool")) == Some(ink::TEXT);
        let Some(Value::Array(points)) = fields.get_mut("points") else { return Err(Unsupported) };
        let count = points.len();
        let already = self.points.min(count);
        points.drain(..already);
        let fresh = !points.is_empty();
        if self.started {
            STYLE.iter().for_each(|key| {
                fields.remove(*key);
            });
        }
        let serial = *cx.serial;
        if writes && self.started && !fresh {
            let mut pen = surface.tools.get(ink::TEXT).cloned().ok_or(Unsupported)?;
            let text = string(fields.get("text")).ok_or(Unsupported)?;
            ink::rewrite(&format!("{}{text}", self.before), &mut pen, surface, cx)?;
            surface.tools.insert(ink::TEXT.to_owned(), pen);
        } else if fresh || !self.started {
            let before = surface.tools.get(ink::TEXT).and_then(|pen| ink::written(pen, surface)).map(str::to_owned);
            if !ink::apply(&fields, area, surface, cx)? {
                return Err(Unsupported);
            }
            if writes && !fresh {
                self.before = before.unwrap_or_default();
            }
        }
        self.started = true;
        self.points = count;
        self.keys.extend(serial + 1..=*cx.serial);
        self.keys.retain(|key| surface.marks.iter().any(|mark| mark.key == *key));
        Ok(())
    }

    fn name(&self, id: &str, surface: &mut Surface, cx: &mut Context) -> Result<(), Unsupported> {
        let older = surface.remove(|mark| mark.id.as_deref() == Some(id) && !self.keys.contains(&mark.key));
        for mark in surface.marks.iter_mut().filter(|mark| self.keys.contains(&mark.key)) {
            mark.id = Some(id.to_owned());
            mark.value.insert("id".into(), json!(id));
        }
        if !older.is_empty() {
            cx.out.effects.push(json!({"op": "draw", "surface": cx.target, "remove": older}));
        }
        Ok(())
    }
}
