//! The inspection state of one realtime session (`RealtimeInspection` in
//! Swift, the bookkeeping half of `RealtimeInspection.cs`): which encoded
//! pictures the service may refer to, the one pending `computer.inspect`
//! request, its acknowledgement deadline, and which geometry a command's
//! capture stamp maps to. Capturing, scaling and encoding stay in the hosts.
//!
//! Clocks: `now` is the caller's monotonic clock in seconds; capture stamps are
//! NTP milliseconds.

use std::collections::VecDeque;

use serde_json::{Value, json};

use crate::commands::value::{Object, integer};

use super::geometry::{Rect, Size, detail_size, pixel, valid_sizes};

/// How long the service has to acknowledge a submitted inspection picture.
pub const ACK_SECONDS: f64 = 3.0;
/// Encoded pictures the service may still refer to.
pub const PICTURES: usize = 1024;

/// A captured frame: video pixels and the display area they show (`ScreenGeometry`).
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Frame {
    pub width: i64,
    pub height: i64,
    pub bounds: Rect,
}

impl Frame {
    fn valid(&self) -> bool {
        self.width > 0 && self.height > 0 && self.bounds.width > 0.0 && self.bounds.height > 0.0 && self.bounds.finite()
    }
}

/// The multi-display composite of the ordinary video (`MultiDisplayLayout`):
/// its size and thumbnail strip width. Only macOS shares several displays.
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Composite {
    pub width: i64,
    pub height: i64,
    pub strip: i64,
}

/// What `begin` needs from a `computer.inspect` command.
#[derive(Clone, Debug, PartialEq)]
pub struct Inspect {
    pub id: String,
    pub kind: String,
    pub field_count: usize,
    pub capture: Option<i64>,
    pub invalid_capture: bool,
}

/// A finished request, for the host to report (`onResult`).
#[derive(Clone, Debug, PartialEq)]
pub struct Outcome {
    pub id: String,
    pub status: &'static str,
    pub code: Option<&'static str>,
    /// The request's start time, only for `succeeded`.
    pub started: Option<f64>,
}

#[derive(Clone, Copy, Debug, PartialEq)]
struct Layout {
    video: Frame,
    detail: Frame,
    pointer: Option<(f64, f64)>,
    composite: bool,
}

#[derive(Clone, Copy, Debug, PartialEq)]
struct Submission {
    capture: i64,
    encoded: Option<i64>,
}

#[derive(Clone, Debug, PartialEq)]
struct Request {
    id: String,
    started: f64,
    video: Frame,
    pointer: Option<(f64, f64)>,
    composite: Option<Composite>,
    layout: Option<Layout>,
    pixels: bool,
    submission: Option<Submission>,
    deadline: Option<f64>,
}

impl Request {
    fn prepared(&self) -> bool {
        self.pixels || self.submission.is_some()
    }
}

/// The detail picture to capture for the pending request.
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Target {
    /// Detail size of the active display, without the thumbnail strip.
    pub size: Size,
    /// Strip width in detail pixels (0 without several displays).
    pub strip: i64,
    /// Pointer position in detail pixels, when it was on the active display.
    pub pointer: Option<(f64, f64)>,
}

/// `begin` got a command that is not a plain `computer.inspect`.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct Unsupported;

/// `prepare` found no detail capture pending.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct NoPending;

/// Why `geometry` refused a command.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum GeometryError {
    /// The detail picture changed under the command (检查画面已过期).
    Expired,
    /// The service has not acknowledged the detail picture yet (尚未确认检查画面).
    Unacknowledged,
    /// The stamp names no picture the client still has (画面已过期或尚未编码).
    Stale,
}

#[derive(Clone, Debug, Default)]
pub struct Inspection {
    request: Option<Request>,
    latest_capture: i64,
    pictures: VecDeque<i64>,
    last_inspection: i64,
    last_layout: Option<Layout>,
    outcomes: Vec<Outcome>,
}

impl Inspection {
    pub fn new() -> Self {
        Self::default()
    }

    /// Requests finished since the last call, in order.
    pub fn take_outcomes(&mut self) -> Vec<Outcome> {
        std::mem::take(&mut self.outcomes)
    }

    pub fn pending_id(&self) -> Option<&str> {
        self.request.as_ref().map(|request| request.id.as_str())
    }

    pub fn waiting(&self) -> bool {
        self.request.as_ref().is_some_and(|request| request.deadline.is_some())
    }

    pub fn deadline(&self) -> Option<f64> {
        self.request.as_ref().and_then(|request| request.deadline)
    }

    /// The pointer in detail pixels while a request has a layout.
    pub fn pointer(&self) -> Option<(f64, f64)> {
        self.request.as_ref().and_then(|request| request.layout).and_then(|layout| layout.pointer)
    }

    pub fn latest_capture(&self) -> i64 {
        self.latest_capture
    }

    pub fn last_inspection(&self) -> i64 {
        self.last_inspection
    }

    /// Detail size of the last acknowledged inspection.
    pub fn last_detail(&self) -> Option<(i64, i64)> {
        self.last_layout.map(|layout| (layout.detail.width, layout.detail.height))
    }

    fn finish(&mut self, status: &'static str, code: Option<&'static str>) {
        let Some(request) = self.request.take() else { return };
        let started = (status == "succeeded").then_some(request.started);
        self.outcomes.push(Outcome { id: request.id, status, code, started });
    }

    fn skip(&mut self, id: &str, code: &'static str) {
        self.outcomes.push(Outcome { id: id.to_owned(), status: "skipped", code: Some(code), started: None });
    }

    /// The user took over: a picture awaiting acknowledgement is skipped.
    pub fn interrupt(&mut self) {
        if self.waiting() {
            self.finish("interrupted", Some("user_input"));
        }
        self.reset();
    }

    /// Forget the request and every picture (new display, pause, reconnect).
    pub fn reset(&mut self) {
        self.request = None;
        self.pictures.clear();
        self.last_inspection = 0;
        self.last_layout = None;
    }

    fn record_picture(&mut self, capture: i64) {
        self.latest_capture = capture;
        if self.pictures.len() == PICTURES {
            self.pictures.pop_front();
        }
        self.pictures.push_back(capture);
    }

    /// An ordinary video frame stamped `capture` was handed to the encoder.
    pub fn record_video(&mut self, capture: i64) {
        if !self.waiting() && capture > self.latest_capture {
            self.record_picture(capture);
        }
    }

    /// Starts a `computer.inspect` request on `frame`. `Err` means the command
    /// itself is unsupported; `Ok(false)` that it finished at once (see
    /// `take_outcomes`) or is the pending one already. `composite` is the
    /// multi-display layout and whether its active display is `frame`.
    pub fn begin(
        &mut self,
        command: &Inspect,
        frame: Frame,
        pointer: Option<(f64, f64)>,
        composite: Option<(Composite, bool)>,
        now: f64,
    ) -> Result<bool, Unsupported> {
        if command.kind != "computer.inspect" || command.field_count != 1 || command.invalid_capture {
            return Err(Unsupported);
        }
        if self.pending_id() == Some(command.id.as_str()) {
            return Ok(false);
        }
        if composite.is_some_and(|(_, active)| !active) {
            self.skip(&command.id, "stale_context");
            return Ok(false);
        }
        if let Some(source) = command.capture
            && self.encoded() == Some(source)
            && self.layout().is_some_and(|layout| layout.video == frame)
        {
            self.acknowledge(source, now);
        }
        let Some(source) = command.capture.filter(|source| {
            *source >= self.last_inspection && self.pictures.contains(source) && frame.valid()
        }) else {
            self.skip(&command.id, "stale_context");
            return Ok(false);
        };
        if source == self.last_inspection {
            self.skip(&command.id, "no_more_detail");
            return Ok(false);
        }
        if self.request.is_some() {
            self.skip(&command.id, "inspection_pending");
            return Ok(false);
        }
        let active = Rect { x: 0.0, y: 0.0, width: frame.width as f64, height: frame.height as f64 };
        self.request = Some(Request {
            id: command.id.clone(),
            started: now,
            video: frame,
            pointer: pointer.filter(|(x, y)| active.contains(*x, *y)),
            composite: composite.map(|(layout, _)| layout),
            layout: None,
            pixels: false,
            submission: None,
            deadline: None,
        });
        Ok(true)
    }

    fn encoded(&self) -> Option<i64> {
        self.request.as_ref().and_then(|request| request.submission).and_then(|submission| submission.encoded)
    }

    fn layout(&self) -> Option<Layout> {
        self.request.as_ref().and_then(|request| request.layout)
    }

    /// The detail size to capture from a display whose native pixel size is
    /// `native`. `None` when nothing is to be captured or the request just
    /// finished (`take_outcomes`).
    pub fn target(&mut self, native: Size) -> Option<Target> {
        let current = self.request.as_ref().filter(|request| !request.prepared())?.clone();
        let frame = current.video;
        let points = Size::new(frame.bounds.width, frame.bounds.height);
        let composite = current.composite.map(|composite| {
            (
                Size::new(frame.width as f64, frame.height as f64),
                Size::new(composite.width as f64, composite.height as f64),
            )
        });
        let detail = (valid_sizes(points, native)
            && (native.width * points.height - native.height * points.width).abs() <= points.width.max(points.height))
        .then(|| detail_size(points, native, composite))
        .flatten();
        let Some(mut size) = detail else {
            self.capture_failed();
            return None;
        };
        let mut strip = 0.0;
        if let Some(video) = current.composite {
            let bottom = video.height > frame.height;
            let ratio = if bottom { size.height / video.height as f64 } else { size.width / video.width as f64 };
            strip = (video.strip as f64 * ratio / 2.0).round() * 2.0;
            if bottom {
                size.height -= strip;
            } else {
                size.width -= strip;
            }
        }
        if !(size.width > frame.width as f64 && size.height > frame.height as f64) {
            self.finish("skipped", Some("no_more_detail"));
            return None;
        }
        let detail = Frame { width: size.width as i64, height: size.height as i64, bounds: frame.bounds };
        let pointer = current.pointer.map(|(x, y)| {
            (pixel(x, frame.width as f64, size.width), pixel(y, frame.height as f64, size.height))
        });
        let layout = Layout { video: frame, detail, pointer, composite: current.composite.is_some() };
        if let Some(request) = self.request.as_mut() {
            request.layout = Some(layout);
        }
        Some(Target { size, strip: strip as i64, pointer })
    }

    /// The host holds a detail picture for `frame`. `Err` when no capture was
    /// pending (`Ok(false)` when the display changed and the request failed).
    pub fn prepare(&mut self, frame: Frame) -> Result<bool, NoPending> {
        let Some(layout) = self.request.as_ref().filter(|request| !request.prepared()).and_then(|r| r.layout) else {
            return Err(NoPending);
        };
        if layout.video != frame {
            self.finish("failed", Some("stale_context"));
            return Ok(false);
        }
        if let Some(request) = self.request.as_mut() {
            request.pixels = true;
        }
        Ok(true)
    }

    /// Capturing or composing the detail picture failed.
    pub fn capture_failed(&mut self) {
        if !self.waiting() {
            self.finish("failed", Some("capture_failed"));
        }
    }

    /// The detail picture went to the encoder stamped `capture`; the service
    /// has until `now + 3 s` to acknowledge it.
    pub fn submitted(&mut self, capture: i64, now: f64) -> bool {
        let ready = self
            .request
            .as_ref()
            .is_some_and(|request| request.pixels && request.deadline.is_none() && request.layout.is_some());
        if !ready {
            return false;
        }
        if capture <= self.latest_capture {
            self.capture_failed();
            return false;
        }
        self.latest_capture = capture;
        if let Some(request) = self.request.as_mut() {
            request.pixels = false;
            request.submission = Some(Submission { capture, encoded: None });
            request.deadline = Some(now + ACK_SECONDS);
        }
        true
    }

    /// The encoder accepted the submitted picture with this capture stamp.
    pub fn encoded_picture(&mut self, capture: i64) {
        if let Some(submission) = self.request.as_mut().and_then(|request| request.submission.as_mut())
            && submission.capture == capture
            && submission.encoded.is_none()
        {
            submission.encoded = Some(capture);
        }
    }

    /// The acknowledgement deadline may have passed.
    pub fn expire(&mut self, now: f64) {
        if self.deadline().is_some_and(|deadline| now >= deadline) {
            self.finish("failed", Some("inspection_timeout"));
        }
    }

    fn acknowledge(&mut self, stamp: i64, now: f64) -> bool {
        let (Some(deadline), Some(layout)) = (self.deadline(), self.layout()) else { return false };
        if now >= deadline {
            self.expire(now);
            return false;
        }
        if self.encoded() != Some(stamp) || stamp != self.latest_capture {
            return false;
        }
        self.record_picture(stamp);
        self.last_inspection = stamp;
        self.last_layout = Some(layout);
        self.finish("succeeded", None);
        true
    }

    /// A service event naming a capture (`computer.inspect.started`,
    /// `telemetry.frame`) acknowledges the pending picture it shows.
    pub fn receive(&mut self, stamp: i64, now: f64) -> bool {
        self.acknowledge(stamp, now)
    }

    /// Whether a command stamped `capture` refers to a picture the client
    /// still has (`belongsToCurrentCapture`).
    pub fn belongs(&self, capture: Option<i64>, invalid_capture: bool, now: f64) -> bool {
        if invalid_capture {
            return false;
        }
        let Some(stamp) = capture else { return true };
        if let Some(deadline) = self.deadline()
            && Some(stamp) == self.encoded()
        {
            return stamp == self.latest_capture && now < deadline;
        }
        stamp >= self.last_inspection && self.pictures.contains(&stamp)
    }

    /// The geometry a command stamped `capture` was issued against: the detail
    /// picture after an inspection, else `frame`. A command naming the pending
    /// picture acknowledges it.
    pub fn geometry(&mut self, capture: Option<i64>, invalid_capture: bool, frame: Frame, now: f64)
    -> Result<Frame, GeometryError> {
        if let Some(stamp) = capture
            && self.waiting()
            && Some(stamp) == self.encoded()
            && (self.layout().is_none_or(|layout| layout.video != frame) || !self.acknowledge(stamp, now))
        {
            return Err(GeometryError::Expired);
        }
        if self.waiting() {
            return Err(GeometryError::Unacknowledged);
        }
        if !self.belongs(capture, invalid_capture, now) {
            return Err(GeometryError::Stale);
        }
        let Some(layout) = self.last_layout.filter(|_| capture == Some(self.last_inspection)) else {
            return Ok(frame);
        };
        if layout.video != frame {
            return Err(GeometryError::Expired);
        }
        Ok(layout.detail)
    }

    /// Whether the last acknowledged inspection carried a multi-display strip.
    pub fn last_composite(&self) -> bool {
        self.last_layout.is_some_and(|layout| layout.composite)
    }
}

/// What `remap` made of a command.
#[derive(Clone, Debug, PartialEq)]
pub enum Remap {
    /// Not a move on a detail picture: run it as it is.
    Unchanged,
    /// The command fields with `x`/`y` mapped from detail to video pixels.
    Mapped(Object),
    /// An absolute move onto the multi-display strip at detail pixel (x, y);
    /// the macOS host maps it through its thumbnail layout.
    Thumbnail(i64, i64),
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum RemapError {
    Geometry(GeometryError),
    Unsupported,
}

/// `{"absolute": n}` or `{"relative": n}`, as `Command::coordinate(axis, 0)`.
fn coordinate(fields: &Object, axis: &str) -> Option<i64> {
    let value = fields.get(axis)?.as_object().filter(|value| value.len() == 1)?;
    integer(value.get("absolute")).or_else(|| integer(value.get("relative")))
}

impl Inspection {
    /// Maps a `computer.move` issued against the detail picture back to video
    /// pixels (`RealtimeInspection.remap`).
    pub fn remap(
        &mut self,
        kind: &str,
        fields: &Object,
        capture: Option<i64>,
        invalid_capture: bool,
        frame: Frame,
        now: f64,
    ) -> Result<Remap, RemapError> {
        let detail = self.geometry(capture, invalid_capture, frame, now).map_err(RemapError::Geometry)?;
        if kind != "computer.move" || detail.width == frame.width || capture.is_none() {
            return Ok(Remap::Unchanged);
        }
        let horizontal = coordinate(fields, "x").ok_or(RemapError::Unsupported)?;
        let vertical = coordinate(fields, "y").ok_or(RemapError::Unsupported)?;
        let relative = |key: &str| fields.get(key).and_then(Value::as_object).is_some_and(|v| v.contains_key("relative"));
        if self.last_composite()
            && !relative("x")
            && !relative("y")
            && (horizontal >= detail.width || vertical >= detail.height)
        {
            return Ok(Remap::Thumbnail(horizontal, vertical));
        }
        let axis = |key: &str, value: i64, source: i64, destination: i64| -> Result<Value, RemapError> {
            if relative(key) {
                if !(value > -source && value < source) {
                    return Err(RemapError::Unsupported);
                }
                let mapped = (value as f64 * destination as f64 / source as f64).round() as i64;
                return Ok(json!({"relative": mapped}));
            }
            if !(0..source).contains(&value) {
                return Err(RemapError::Unsupported);
            }
            Ok(json!({"absolute": pixel(value as f64, source as f64, destination as f64) as i64}))
        };
        let mut mapped = fields.clone();
        mapped.insert("x".into(), axis("x", horizontal, detail.width, frame.width)?);
        mapped.insert("y".into(), axis("y", vertical, detail.height, frame.height)?);
        Ok(Remap::Mapped(mapped))
    }
}
