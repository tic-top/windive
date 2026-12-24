use serde_json::{Value, json};

use super::board::Board;
use super::cursor::{Note, Sprite};
use super::platter::{Canvas, Layout, Row, Text};
use crate::commands::value::{number, unsigned};
use crate::inspection::geometry::Rect;

fn numbers<const N: usize>(value: Option<&Value>) -> Option<[f64; N]> {
    let values = value?.as_array().filter(|values| values.len() == N)?;
    let mut numbers = [0.0; N];
    for (slot, value) in numbers.iter_mut().zip(values) {
        *slot = number(Some(value))?;
    }
    Some(numbers)
}

fn text(value: &Value) -> Option<Text> {
    let [size, ascent, descent, line] = numbers(value.get("font"))?;
    let [x, y] = numbers(value.get("at"))?;
    let [width, height] = numbers(value.get("canvas"))?;
    let platter = value.get("platter")?.as_bool()?;
    Some(Text { size, ascent, descent, line, anchor: (x, y), canvas: Canvas { width, height }, platter })
}

fn rows(value: &Value, text: &Text) -> Option<Vec<Row>> {
    let row = |row: &Value| {
        let [baseline, width, trailing] = numbers(row.get("line"))?;
        Some(Row { x: 0.0, baseline, width, trailing, rtl: row.get("rtl")? == &Value::Bool(true) })
    };
    let mut rows = value.get("rows")?.as_array()?.iter().map(row).collect::<Option<Vec<_>>>()?;
    let fitting = text.place(&mut rows);
    rows.truncate(fitting);
    Some(rows)
}

fn laid(request: &Value, text: &Text, rows: &[Row]) -> Option<Layout> {
    match request.get("written").filter(|written| !written.is_null()) {
        Some(written) => {
            let [row, width, previous] = numbers(Some(written))?;
            text.writing(rows, row as usize, width, previous)
        }
        None => text.layout(rows),
    }
}

fn sides(rect: Rect) -> Value {
    json!([rect.x, rect.y, rect.width, rect.height])
}

pub(super) fn direction(request: &Value) -> Option<Value> {
    Some(json!({"ok": super::direction::rtl(request.get("text")?.as_str()?.chars())}))
}

pub(super) fn layout(request: &Value) -> Option<Value> {
    let text = text(request)?;
    let rows = rows(request, &text)?;
    let layout = laid(request, &text, &rows)?;
    let rows: Vec<Value> = rows.iter().map(|row| json!([row.x, row.baseline])).collect();
    Some(
        json!({"ok": {"rows": rows, "wrap": text.wrap(), "body": sides(layout.body), "corner": layout.corner, "dot": [layout.x, layout.y],
                       "multiline": layout.multiline, "rtl": layout.rtl, "emerging": layout.emerging}}),
    )
}

fn shown(sprite: &Sprite) -> Value {
    json!({"mark": sprite.mark, "extent": sides(sprite.extent), "body": sides(sprite.body), "corner": sprite.corner,
           "multiline": sprite.multiline, "platter": sprite.platter, "flying": sprite.flying,
           "bridged": sprite.bridged, "fill": sprite.fill, "ink": sprite.ink, "size": sprite.size,
           "dot": [sprite.x, sprite.y], "radius": sprite.radius, "opacity": sprite.opacity,
           "softness": sprite.softness, "reveal": sprite.reveal, "feather": sprite.feather,
           "strength": sprite.strength})
}

pub(super) fn session(board: &mut Board, request: &Value, surface: impl Fn() -> Option<Option<u64>>) -> Option<Value> {
    if let Some(reduced) = request.get("reduced") {
        board.reduce(reduced.as_bool()?);
        return Some(json!({"ok": null}));
    }
    let now = number(request.get("now"))?;
    let cursors = board.cursors(surface()?)?;
    if let Some(key) = request.get("key") {
        let text = text(request)?;
        let rows = rows(request, &text)?;
        let colour = |name: &str| numbers::<4>(request.get(name));
        cursors.describe(
            Note {
                key: unsigned(Some(key))?,
                text,
                layout: laid(request, &text, &rows)?,
                whole: text.layout(&rows)?.body,
                ink: colour("ink")?,
                fill: colour("fill")?,
            },
            now,
        );
        return Some(json!({"ok": null}));
    }
    let sprite = cursors.sprite(unsigned(request.get("index"))? as usize, now);
    Some(json!({"ok": sprite.as_ref().map(shown)}))
}
