//! JSON protocol of `skydive_inspection_call` (core/include/SkydiveCore.h).
//!
//! A request is `{"op": ..., ...}`. Replies on a handle are
//! `{"ok": value, "results": [...], "state": {...}}` or
//! `{"error": kind, "results": [...], "state": {...}}`; `results` lists the
//! requests that finished during the call (`{"id", "status", "code"?,
//! "started"?}`) for the host to report. Stateless ops (handle NULL) reply
//! `{"ok": value}` or `{"error": kind}`.
//!
//! Shapes: a size is `[width, height]`; a frame is `{"width", "height",
//! "bounds": [x, y, width, height]}` (video pixels and the display area in
//! screen points or pixels); a command is `{"id", "type", "fields": {...},
//! "captureNTP"?, "invalidCapture"?}`; `now` is the host's monotonic clock in
//! seconds.
//!
//! Handle ops: `begin {command, frame, pointer?, composite?: {width, height,
//! strip, active}, now}`, `target {native}`, `prepare {frame}`,
//! `captureFailed`, `recordVideo {capture}`, `submitted {capture, now}`,
//! `encoded {capture}`, `expire {now}`, `receive {event, now}`, `belongs
//! {captureNTP?, invalidCapture?, now}`, `geometry {command, frame, now}`,
//! `remap {command, frame, now}`, `interrupt`, `reset`, `state`.
//!
//! Stateless ops: `videoSize {points, native, strip?}`, `detailSize {points,
//! native, active?, composite?}`, `fit {native, budget, extra?}`, `edgeSize
//! {native}`, `stripSize {base, strip}`, `streamSize {base, points, native,
//! extra?}`, `blocks {size, extra?}`, `targetBitrate {pixels, fps, scale}`, `captureTime {ntpNS}`, `encoderNTP {rtp,
//! captureNTP}`, `pixel {value, source, destination}`, `frameToScreen {x, y,
//! frame}`, `screenToFrame {x, y, frame, clamped?}`, `eventCapture {event}`,
//! `fixtureTranscript {fixture}` (tests/fixtures/inspection; replies
//! `{"ok": [{session, request, response}]}` or `{"error": "badRequest",
//! "message"}`).

use serde_json::{Value, json};

use super::geometry::{self, Rect, Size};
use super::scale::scaled_video_size;
use super::state::{Composite, Frame, GeometryError, Inspect, Inspection, Remap, RemapError};
use crate::commands::value::{Object, integer, number, string, unsigned};

#[derive(Debug)]
struct Bad;

fn float(request: &Value, key: &str) -> Result<f64, Bad> {
    number(request.get(key)).ok_or(Bad)
}

fn int(request: &Value, key: &str) -> Result<i64, Bad> {
    integer(request.get(key)).ok_or(Bad)
}

fn size(value: Option<&Value>) -> Result<Size, Bad> {
    let array = value.and_then(Value::as_array).filter(|array| array.len() == 2).ok_or(Bad)?;
    Ok(Size::new(number(array.first()).ok_or(Bad)?, number(array.get(1)).ok_or(Bad)?))
}

fn optional_size(value: Option<&Value>) -> Result<Size, Bad> {
    if value.is_none_or(Value::is_null) { Ok(Size::ZERO) } else { size(value) }
}

fn point(value: Option<&Value>) -> Result<Option<(f64, f64)>, Bad> {
    if value.is_none_or(Value::is_null) {
        return Ok(None);
    }
    let point = size(value)?;
    Ok(Some((point.width, point.height)))
}

fn frame(value: Option<&Value>) -> Result<Frame, Bad> {
    let value = value.filter(|value| value.is_object()).ok_or(Bad)?;
    let bounds = value.get("bounds").and_then(Value::as_array).filter(|array| array.len() == 4).ok_or(Bad)?;
    let edge = |index: usize| number(bounds.get(index)).ok_or(Bad);
    Ok(Frame {
        width: int(value, "width")?,
        height: int(value, "height")?,
        bounds: Rect { x: edge(0)?, y: edge(1)?, width: edge(2)?, height: edge(3)? },
    })
}

fn size_json(size: Size) -> Value {
    json!([size.width, size.height])
}

fn frame_json(frame: Frame) -> Value {
    let bounds = frame.bounds;
    json!({"width": frame.width, "height": frame.height,
           "bounds": [bounds.x, bounds.y, bounds.width, bounds.height]})
}

struct Command {
    id: String,
    kind: String,
    fields: Object,
    capture: Option<i64>,
    invalid: bool,
}

fn command(value: Option<&Value>) -> Result<Command, Bad> {
    let value = value.filter(|value| value.is_object()).ok_or(Bad)?;
    let capture = match value.get("captureNTP") {
        None | Some(Value::Null) => None,
        other => Some(integer(other).ok_or(Bad)?),
    };
    Ok(Command {
        id: string(value.get("id")).ok_or(Bad)?.to_owned(),
        kind: string(value.get("type")).ok_or(Bad)?.to_owned(),
        fields: value.get("fields").and_then(Value::as_object).cloned().ok_or(Bad)?,
        capture,
        invalid: value.get("invalidCapture").and_then(Value::as_bool).unwrap_or(false),
    })
}

/// The capture stamp a service event names (`RealtimeInspection.eventCapture`).
pub fn event_capture(event: &Value) -> Option<i64> {
    let kind = string(event.get("type"))?;
    if kind != "computer.inspect.started" && kind != "telemetry.frame" {
        return None;
    }
    let stamp = integer(event.get("input_video_capture_ntp_ms")).filter(|stamp| *stamp > 0)?;
    if kind == "telemetry.frame" && unsigned(event.get("frame_id")).is_none() {
        return None;
    }
    Some(stamp)
}

fn stateless(request: &Value) -> Result<Value, Bad> {
    let op = string(request.get("op")).ok_or(Bad)?;
    let optional = |value: Option<Size>| value.map_or(Value::Null, size_json);
    Ok(match op {
        "videoSize" => optional(scaled_video_size(
            size(request.get("points"))?,
            size(request.get("native"))?,
            if request.get("strip").is_none() { 0.0 } else { float(request, "strip")? },
            request.get("scale").and_then(Value::as_str),
        )),
        "detailSize" => {
            let multi = match (request.get("active"), request.get("composite")) {
                (None, None) => None,
                (active, composite) => Some((size(active)?, size(composite)?)),
            };
            optional(geometry::detail_size(size(request.get("points"))?, size(request.get("native"))?, multi))
        }
        "fit" => size_json(geometry::fit(
            size(request.get("native"))?,
            int(request, "budget")?,
            optional_size(request.get("extra"))?,
        )),
        "edgeSize" => size_json(geometry::edge_size(size(request.get("native"))?)),
        "stripSize" => size_json(geometry::strip_size(size(request.get("base"))?, float(request, "strip")?)),
        "streamSize" => size_json(geometry::stream_size(
            size(request.get("base"))?,
            size(request.get("points"))?,
            size(request.get("native"))?,
            optional_size(request.get("extra"))?,
        )),
        "blocks" => json!(geometry::blocks(size(request.get("size"))?, optional_size(request.get("extra"))?)),
        "targetBitrate" => json!(geometry::target_bitrate(int(request, "pixels")?, float(request, "fps")?, float(request, "scale")?)),
        "captureTime" => {
            let (fixed, milliseconds) = geometry::capture_time(unsigned(request.get("ntpNS")).ok_or(Bad)?);
            json!({"fixedPoint": fixed, "milliseconds": milliseconds})
        }
        "encoderNTP" => {
            let rtp = unsigned(request.get("rtp")).and_then(|rtp| u32::try_from(rtp).ok()).ok_or(Bad)?;
            json!(geometry::encoder_ntp(rtp, int(request, "captureNTP")?))
        }
        "pixel" => json!(geometry::pixel(
            float(request, "value")?,
            float(request, "source")?,
            float(request, "destination")?
        )),
        "frameToScreen" => {
            let frame = frame(request.get("frame"))?;
            geometry::frame_to_screen(int(request, "x")?, int(request, "y")?, frame.width, frame.height, frame.bounds)
                .map_or(Value::Null, |(x, y)| json!([x, y]))
        }
        "screenToFrame" => {
            let frame = frame(request.get("frame"))?;
            let clamped = request.get("clamped").and_then(Value::as_bool).unwrap_or(false);
            geometry::screen_to_frame(
                float(request, "x")?,
                float(request, "y")?,
                frame.width,
                frame.height,
                frame.bounds,
                clamped,
            )
            .map_or(Value::Null, |(x, y)| json!([x, y]))
        }
        "eventCapture" => json!(event_capture(request.get("event").ok_or(Bad)?)),
        _ => return Err(Bad),
    })
}

fn state(inspection: &Inspection) -> Value {
    json!({
        "pending": inspection.pending_id(),
        "waiting": inspection.waiting(),
        "deadline": inspection.deadline(),
        "pointer": inspection.pointer().map(|(x, y)| json!([x, y])),
        "latestCapture": inspection.latest_capture(),
        "lastInspection": inspection.last_inspection(),
        "lastDetail": inspection.last_detail().map(|(w, h)| json!([w, h])),
    })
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

fn geometry_error(error: GeometryError) -> Failure {
    Failure::Kind(match error {
        GeometryError::Expired => "expired",
        GeometryError::Unacknowledged => "unacknowledged",
        GeometryError::Stale => "stale",
    })
}

fn stateful(inspection: &mut Inspection, request: &Value) -> Result<Value, Failure> {
    let op = string(request.get("op")).ok_or(Bad)?;
    let now = || float(request, "now");
    Ok(match op {
        "begin" => {
            let command = command(request.get("command"))?;
            let composite = match request.get("composite") {
                None | Some(Value::Null) => None,
                Some(value) => Some((
                    Composite { width: int(value, "width")?, height: int(value, "height")?, strip: int(value, "strip")? },
                    value.get("active").and_then(Value::as_bool).ok_or(Bad)?,
                )),
            };
            let inspect = Inspect {
                id: command.id,
                kind: command.kind,
                field_count: command.fields.len(),
                capture: command.capture,
                invalid_capture: command.invalid,
            };
            let started = inspection
                .begin(&inspect, frame(request.get("frame"))?, point(request.get("pointer"))?, composite, now()?)
                .map_err(|_| Failure::Kind("unsupported"))?;
            json!(started)
        }
        "target" => match inspection.target(size(request.get("native"))?) {
            None => Value::Null,
            Some(target) => json!({
                "size": size_json(target.size),
                "strip": target.strip,
                "pointer": target.pointer.map(|(x, y)| json!([x, y])),
            }),
        },
        "prepare" => json!(inspection.prepare(frame(request.get("frame"))?).map_err(|_| Failure::Kind("noPending"))?),
        "captureFailed" => {
            inspection.capture_failed();
            Value::Null
        }
        "recordVideo" => {
            inspection.record_video(int(request, "capture")?);
            Value::Null
        }
        "submitted" => json!(inspection.submitted(int(request, "capture")?, now()?)),
        "encoded" => {
            inspection.encoded_picture(int(request, "capture")?);
            Value::Null
        }
        "expire" => {
            inspection.expire(now()?);
            Value::Null
        }
        "receive" => {
            let now = now()?;
            let event = request.get("event").ok_or(Bad)?;
            json!(event_capture(event).is_some_and(|stamp| inspection.receive(stamp, now)))
        }
        "receiveUpdate" => {
            let now = now()?;
            let capture = request["update"]
                .as_object()
                .and_then(crate::commands::command::Command::from_update)
                .and_then(|update| update.capture_ntp);
            let Some(stamp) = capture else { return Ok(json!(false)) };
            let frame = frame(request.get("frame"))?;
            json!(inspection.waiting() && inspection.geometry(Some(stamp), false, frame, now).is_ok())
        }
        "belongs" => {
            let capture = match request.get("captureNTP") {
                None | Some(Value::Null) => None,
                other => Some(integer(other).ok_or(Bad)?),
            };
            let invalid = request.get("invalidCapture").and_then(Value::as_bool).unwrap_or(false);
            json!(inspection.belongs(capture, invalid, now()?))
        }
        "geometry" => {
            let command = command(request.get("command"))?;
            let frame = frame(request.get("frame"))?;
            frame_json(inspection.geometry(command.capture, command.invalid, frame, now()?).map_err(geometry_error)?)
        }
        "remap" => {
            let command = command(request.get("command"))?;
            let frame = frame(request.get("frame"))?;
            let remap = inspection.remap(&command.kind, &command.fields, command.capture, command.invalid, frame, now()?);
            match remap {
                Ok(Remap::Unchanged) => json!({"unchanged": true}),
                Ok(Remap::Mapped(fields)) => json!({"fields": fields}),
                Ok(Remap::Thumbnail(x, y)) => json!({"thumbnail": [x, y]}),
                Err(RemapError::Unsupported) => return Err(Failure::Kind("unsupported")),
                Err(RemapError::Geometry(error)) => return Err(geometry_error(error)),
            }
        }
        "interrupt" => {
            inspection.interrupt();
            Value::Null
        }
        "reset" => {
            inspection.reset();
            Value::Null
        }
        "state" => Value::Null,
        _ => return Err(Failure::Bad),
    })
}

/// One request; `inspection` is `None` for the stateless ops.
pub fn call(inspection: Option<&mut Inspection>, request: &Value) -> Value {
    if inspection.is_none() && request.get("op").and_then(Value::as_str) == Some("fixtureTranscript") {
        let Some(fixture) = request.get("fixture") else { return json!({"error": "badRequest"}) };
        return match crate::commands::fixture::replay::<Inspection>(fixture, call) {
            Ok(calls) => json!({"ok": calls}),
            Err(message) => json!({"error": "badRequest", "message": message}),
        };
    }
    let Some(inspection) = inspection else {
        return match stateless(request) {
            Ok(value) => json!({"ok": value}),
            Err(Bad) => json!({"error": "badRequest"}),
        };
    };
    let result = stateful(inspection, request);
    let results: Vec<Value> = inspection
        .take_outcomes()
        .into_iter()
        .map(|outcome| {
            let mut value = json!({"id": outcome.id, "status": outcome.status});
            if let Some(code) = outcome.code {
                value["code"] = json!(code);
            }
            if let Some(started) = outcome.started {
                value["started"] = json!(started);
            }
            value
        })
        .collect();
    let mut reply = match result {
        Ok(value) => json!({"ok": value}),
        Err(Failure::Bad) => json!({"error": "badRequest"}),
        Err(Failure::Kind(kind)) => json!({"error": kind}),
    };
    reply["results"] = Value::Array(results);
    reply["state"] = state(inspection);
    reply
}
