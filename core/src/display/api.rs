//! JSON protocol of `skydive_display_call` (core/include/SkydiveCore.h), used
//! for the language-neutral fixtures (tests/fixtures/display). The hosts call
//! the plain C functions per frame and per command; this protocol runs the
//! same code so the fixtures can be replayed by cargo, Swift and C#.
//!
//! Replies on a handle are `{"ok": value, "state": {...}}` or `{"error":
//! kind, "state": {...}}`; stateless ops (handle NULL) reply `{"ok": value}`
//! or `{"error": kind}`.
//!
//! Shapes: a size is `[width, height]`, a point `[x, y]`, a rect `[x, y,
//! width, height]`; a layout is `{"width", "height", "activeWidth",
//! "activeHeight", "strip", "bottom", "tiles": [rect...]}`.
//!
//! Stateless ops: `layout {active, activeBounds, displays, strip?}` (strip
//! defaults to 112; errors `arrange`, `noRoom`, `display`), `hit {layout, x,
//! y}` (`"desktop"`, `"invalid"` or the tile index), `remap {detail, video,
//! x, y}` (point or null), `view {displays, active, pointer?}` (`{view,
//! cursor, x, y}` or null), `viewPayload {view, cursor?, x?, y?}` (10 bytes or
//! null), `cursorRect {pointer, bounds, frame, arrow, hotspot, topLeft?}`
//! (rect or null), `fixtureTranscript {fixture}`.
//!
//! Handle ops (the thumbnail preview of `DisplayPointer`): `route {layout?,
//! command: "move"|"leftClick"|"pass"|"other", x?, y?, absolute?, holding?}`
//! (`{"route": "input"|"preview"|"select"|"unsupported", "tile"?}`), `reset`,
//! `state`.

use serde_json::{Value, json};

use super::{Command, Hit, Layout, LayoutError, Preview, Rect, Route, STRIP, Size};
use crate::commands::value::{integer, number, string};

#[derive(Debug)]
struct Bad;

fn int(request: &Value, key: &str) -> Result<i64, Bad> {
    integer(request.get(key)).ok_or(Bad)
}

fn numbers<const N: usize>(value: Option<&Value>) -> Result<[f64; N], Bad> {
    let array = value.and_then(Value::as_array).filter(|array| array.len() == N).ok_or(Bad)?;
    let mut out = [0.0; N];
    for (slot, item) in out.iter_mut().zip(array) {
        *slot = number(Some(item)).ok_or(Bad)?;
    }
    Ok(out)
}

fn size(value: Option<&Value>) -> Result<Size, Bad> {
    let [width, height] = numbers(value)?;
    Ok(Size::new(width, height))
}

fn point(value: Option<&Value>) -> Result<(f64, f64), Bad> {
    let [x, y] = numbers(value)?;
    Ok((x, y))
}

fn rect(value: Option<&Value>) -> Result<Rect, Bad> {
    let [x, y, width, height] = numbers(value)?;
    Ok(Rect::new(x, y, width, height))
}

fn rects(value: Option<&Value>) -> Result<Vec<Rect>, Bad> {
    value.and_then(Value::as_array).ok_or(Bad)?.iter().map(|item| rect(Some(item))).collect()
}

fn rect_json(rect: Rect) -> Value {
    json!([rect.x, rect.y, rect.width, rect.height])
}

fn layout_json(layout: &Layout, tiles: &[Rect]) -> Value {
    json!({
        "width": layout.width, "height": layout.height,
        "activeWidth": layout.active_width, "activeHeight": layout.active_height,
        "strip": layout.strip, "bottom": layout.bottom != 0,
        "tiles": tiles.iter().copied().map(rect_json).collect::<Vec<_>>(),
    })
}

fn layout(value: Option<&Value>) -> Result<(Layout, Vec<Rect>), Bad> {
    let value = value.filter(|value| value.is_object()).ok_or(Bad)?;
    let tiles = rects(value.get("tiles"))?;
    let layout = Layout {
        width: int(value, "width")?,
        height: int(value, "height")?,
        active_width: int(value, "activeWidth")?,
        active_height: int(value, "activeHeight")?,
        strip: int(value, "strip")?,
        bottom: value.get("bottom").and_then(Value::as_bool).ok_or(Bad)? as i32,
        count: i32::try_from(tiles.len()).map_err(|_| Bad)?,
    };
    Ok((layout, tiles))
}

fn optional<T>(value: Option<&Value>, parse: impl Fn(Option<&Value>) -> Result<T, Bad>) -> Result<Option<T>, Bad> {
    if value.is_none_or(Value::is_null) { Ok(None) } else { parse(value).map(Some) }
}

fn optional_int(request: &Value, key: &str) -> Result<Option<i64>, Bad> {
    optional(request.get(key), |value| integer(value).ok_or(Bad))
}

enum Failure {
    Bad,
    Kind(&'static str),
}

impl From<Bad> for Failure {
    fn from(_: Bad) -> Self {
        Failure::Bad
    }
}

fn hit_json(hit: Hit) -> Value {
    match hit {
        Hit::Desktop => json!("desktop"),
        Hit::Thumbnail(index) => json!(index),
        Hit::Invalid => json!("invalid"),
    }
}

fn stateless(request: &Value) -> Result<Value, Failure> {
    let op = string(request.get("op")).ok_or(Bad)?;
    Ok(match op {
        "layout" => {
            let active = size(request.get("active"))?;
            let strip = optional_int(request, "strip")?.unwrap_or(STRIP);
            let arranged = super::layout(
                active.width as i64,
                active.height as i64,
                rect(request.get("activeBounds"))?,
                &rects(request.get("displays"))?,
                strip,
            );
            match arranged {
                Ok((layout, tiles)) => layout_json(&layout, &tiles),
                Err(error) => {
                    return Err(Failure::Kind(match error {
                        LayoutError::Arrange => "arrange",
                        LayoutError::NoRoom => "noRoom",
                        LayoutError::Display => "display",
                    }));
                }
            }
        }
        "hit" => {
            let (layout, tiles) = layout(request.get("layout"))?;
            hit_json(super::hit(&layout, &tiles, int(request, "x")?, int(request, "y")?))
        }
        "remap" => {
            let (detail, detail_tiles) = layout(request.get("detail"))?;
            let (video, video_tiles) = layout(request.get("video"))?;
            super::remap(&detail, &detail_tiles, &video, &video_tiles, int(request, "x")?, int(request, "y")?)
                .map_or(Value::Null, |(x, y)| json!([x, y]))
        }
        "view" => {
            let displays = rects(request.get("displays"))?;
            let active = usize::try_from(int(request, "active")?).map_err(|_| Bad)?;
            let pointer = optional(request.get("pointer"), point)?;
            super::view(&displays, active, pointer)
                .map_or(Value::Null, |view| json!({"view": view.view, "cursor": view.cursor, "x": view.x, "y": view.y}))
        }
        "viewPayload" => super::view_payload(
            int(request, "view")?,
            optional_int(request, "cursor")?,
            optional_int(request, "x")?,
            optional_int(request, "y")?,
        )
        .map_or(Value::Null, |payload| json!(payload)),
        "outline" => json!(super::outline(rect(request.get("tile"))?)),
        "fit" => {
            let source = size(request.get("source"))?;
            rect_json(super::fit(rect(request.get("tile"))?, source.width, source.height))
        }
        "cursorRect" => super::cursor_rect(
            point(request.get("pointer"))?,
            rect(request.get("bounds"))?,
            size(request.get("frame"))?,
            size(request.get("arrow"))?,
            point(request.get("hotspot"))?,
            request.get("topLeft").and_then(Value::as_bool).unwrap_or(false),
        )
        .map_or(Value::Null, rect_json),
        _ => return Err(Failure::Bad),
    })
}

fn state(preview: &Preview) -> Value {
    json!({
        "preview": (preview.active != 0).then(|| json!({"tile": preview.tile, "x": preview.x, "y": preview.y})),
    })
}

fn stateful(preview: &mut Preview, request: &Value) -> Result<Value, Failure> {
    let op = string(request.get("op")).ok_or(Bad)?;
    Ok(match op {
        "route" => {
            let arranged = optional(request.get("layout"), layout)?;
            let command = match string(request.get("command")).ok_or(Bad)? {
                "move" => Command::Move {
                    x: int(request, "x")?,
                    y: int(request, "y")?,
                    absolute: request.get("absolute").and_then(Value::as_bool).unwrap_or(false),
                },
                "leftClick" => Command::LeftClick,
                "pass" => Command::Pass,
                "other" => Command::Other,
                _ => return Err(Failure::Bad),
            };
            let holding = request.get("holding").and_then(Value::as_bool).unwrap_or(false);
            let route = super::route(
                arranged.as_ref().map(|(layout, tiles)| (layout, tiles.as_slice())),
                preview,
                command,
                holding,
            );
            match route {
                Route::Input => json!({"route": "input"}),
                Route::Preview => json!({"route": "preview"}),
                Route::Select(tile) => json!({"route": "select", "tile": tile}),
                Route::Unsupported => json!({"route": "unsupported"}),
            }
        }
        "reset" => {
            *preview = Preview::default();
            Value::Null
        }
        "state" => Value::Null,
        _ => return Err(Failure::Bad),
    })
}

fn failure_json(failure: Failure) -> Value {
    match failure {
        Failure::Bad => json!({"error": "badRequest"}),
        Failure::Kind(kind) => json!({"error": kind}),
    }
}

/// One request; `preview` is the handle's state, `None` for the stateless ops.
pub fn call(preview: Option<&mut Preview>, request: &Value) -> Value {
    if preview.is_none() && request.get("op").and_then(Value::as_str) == Some("fixtureTranscript") {
        let Some(fixture) = request.get("fixture") else { return json!({"error": "badRequest"}) };
        return match crate::commands::fixture::replay::<Preview>(fixture, call) {
            Ok(calls) => json!({"ok": calls}),
            Err(message) => json!({"error": "badRequest", "message": message}),
        };
    }
    let Some(preview) = preview else {
        return match stateless(request) {
            Ok(value) => json!({"ok": value}),
            Err(failure) => failure_json(failure),
        };
    };
    let mut reply = match stateful(preview, request) {
        Ok(value) => json!({"ok": value}),
        Err(failure) => failure_json(failure),
    };
    reply["state"] = state(preview);
    reply
}
