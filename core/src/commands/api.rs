//! JSON request/response surface of [`Session`], used by the C ABI
//! (`skydive_commands_call`) and by the fixture runner.
//!
//! A request is `{"op": name, ...fields}`. The response is `{"ok": value}` or
//! `{"error": failureName}` (plus `"message"` for malformed requests); calls
//! on a session also carry `"state"`. Clocks are fields of the request:
//! `nowNtp` (NTP milliseconds, wall clock), `now` (seconds on the caller's
//! inspection or monotonic clock).
//!
//! A command travels as [`Command::to_json`]:
//! `{id, type, fields, captureNTP, invalidCapture, setsPointerTarget, usesPointerTarget}`.
//!
//! | op (session) | fields | ok |
//! |---|---|---|
//! | `batch` | `seq` (the event's `batch_seq`, as received) | whether to apply the batch (a repeat or older one is ignored) |
//! | `apply` | `updates` (as received), `gate`: `{input, frame, stale, reviewing?, reviewed?, inspectionID?}`, `nowNtp` | `{cancelActive, cancelInspection, reviewCancellation, cancelReview, invalidateReview, invalidatePointer, skipped}` |
//! | `safety` | `event` (`computer.safety.*`) | `null`, `"blocked"` or `"incomplete"` |
//! | `track` | `id` | `null` |
//! | `accept` | `event` (`input.accepted`), `latest`? | whether to treat it as the receipt of the latest input |
//! | `clearReceipts`, `endActive`, `clearPreviews`, `state` | | `null` |
//! | `interrupt` | `nowNtp` | `null` |
//! | `fresh` | `command`, `nowNtp` | whether the command's frame is fresh (and records it) |
//! | `startNext`, `takeReviewCancellation` | | a command or `null` |
//! | `drain` | | the commands that were pending |
//! | `previews` | | drafts `{id, tool, color, size, at, text, points}` |
//! | `marks` | `frame`: `{width, height, bounds: [x, y, w, h]}` | marks to draw, in screen points |
//!
//! `gate.input` false refuses everything but `computer.confirm.cancel`,
//! `stop`, `hangup` and `release`; `gate.frame` false or a command id in
//! `gate.stale` (its capture is not one the host still owns, see
//! `captures`) refuses everything else but `computer.task.finish`; the rest
//! must pass the freshness check at `nowNtp`.
//!
//! | op (stateless) | fields | ok |
//! |---|---|---|
//! | `captures` | `updates` | `[{id, type, captureNTP, invalidCapture, needsFrame, requireRecordedFrame}]` for complete `ready` updates |
//! | `parse` | `update` | a command or `null` |
//! | `action` | `command`, `pointer`: `[x, y]` or `null`, `now`, `platform` (`macos` \| `windows`) | a neutral action (see [`Command::action`]) |
//! | `settle` | `action` (from `action`), `held`: the hold actions still held (as `settle` returned them), `dragging`, `hotkey` (a `computer.hotkey`) | the action to perform ([`super::held`]) |
//! | `heldTimeout` | | seconds after the last command that held input is released ([`super::held::RELEASE_AFTER_SECONDS`]) |
//! | `wheelDelta` | `points` (a `scroll` axis, positive up or right), `lines` (Windows lines or columns per notch), `carry` | `{delta, carry}`: Windows wheel delta and the fraction for the next scroll on that axis ([`super::wheel`]) |
//! | `actionKinds` | | `{version, kinds}`: the closed set `action` returns |
//! | `coordinate` | `command`, `axis`, `origin` | frame pixel |
//! | `displayIntent` | remapped `fields`, `pointer`: preview or model pixel `[x,y]` or `null` | `{command, x, y, absolute}` for `skydive_display_route` |
//! | `integer` | `command`, `name`, `fallback`? | integer field |
//! | `key` | `command`, `platform` | `{chords}`, `{character}` or (macOS) `{symbolic}` ([`super::keymap`]) |
//! | `delay` | `command`, `now` | seconds |
//! | `confirmRequest` | `command`, `frame`: `{width, height}`, `holding` | `{id, action, at, ms}` or `null` |
//! | `confirmCancelValid` | `command` | bool |
//! | `reviewDecide` | `outcome`?, `decision`, `deadline`, `now` | outcome or `null` |
//! | `reviewCheck` | `outcome`?, `deadline`, `now`, `current` | `{outcome, status, code}` or `null` |
//! | `fixtureTranscript` | `fixture` | see [`super::fixture`] |

use serde_json::{Value, json};

use super::command::{ACTION_KINDS, ACTION_VERSION, Command};
use crate::session_info::Platform;
use super::confirm::{self, Outcome};
use super::fault;
use super::held;
use super::keyboard;
use super::scope::{Activity, Scope};
use super::preview::{self, Frame};
use super::value::{Object, integer, number};
use super::{Failure, Session};

enum Error {
    Failure(Failure),
    Bad(String),
}

impl From<Failure> for Error {
    fn from(failure: Failure) -> Self {
        Self::Failure(failure)
    }
}

type Reply = Result<Value, Error>;

fn bad(message: impl Into<String>) -> Error {
    Error::Bad(message.into())
}

fn field<'a>(request: &'a Value, key: &str) -> Result<&'a Value, Error> {
    request.get(key).ok_or_else(|| bad(format!("missing {key}")))
}

fn text<'a>(request: &'a Value, key: &str) -> Result<&'a str, Error> {
    request.get(key).and_then(Value::as_str).ok_or_else(|| bad(format!("{key} must be a string")))
}

fn flag(request: &Value, key: &str) -> Result<bool, Error> {
    request.get(key).and_then(Value::as_bool).ok_or_else(|| bad(format!("{key} must be a bool")))
}

fn real(request: &Value, key: &str) -> Result<f64, Error> {
    number(request.get(key)).ok_or_else(|| bad(format!("{key} must be a number")))
}

fn whole(request: &Value, key: &str) -> Result<i64, Error> {
    integer(request.get(key)).ok_or_else(|| bad(format!("{key} must be an integer")))
}

fn object<'a>(request: &'a Value, key: &str) -> Result<&'a Object, Error> {
    request.get(key).and_then(Value::as_object).ok_or_else(|| bad(format!("{key} must be an object")))
}

fn command(request: &Value) -> Result<Command, Error> {
    Command::from_json(field(request, "command")?).ok_or_else(|| bad("invalid command"))
}

fn commands(list: &[Command]) -> Value {
    list.iter().map(Command::to_json).collect()
}

fn optional(command: Option<Command>) -> Value {
    command.as_ref().map_or(Value::Null, Command::to_json)
}

fn outcome(request: &Value, key: &str) -> Result<Option<Outcome>, Error> {
    match request.get(key) {
        None | Some(Value::Null) => Ok(None),
        Some(Value::String(name)) => Outcome::parse(name).map(Some).ok_or_else(|| bad(format!("unknown outcome {name}"))),
        Some(_) => Err(bad(format!("{key} must be an outcome name"))),
    }
}

/// The `updates` of a `computer.commands` event: every entry an object.
fn updates(request: &Value) -> Result<Vec<Object>, Failure> {
    let list = request.get("updates").and_then(Value::as_array).ok_or(Failure::InvalidUpdates)?;
    list.iter().map(|u| u.as_object().cloned().ok_or(Failure::InvalidUpdates)).collect()
}

/// What hosts cache after every call.
pub fn state(session: &Session) -> Value {
    json!({
        "empty": session.queue.is_empty(),
        "hasStop": session.queue.has_stop(),
        "active": session.queue.active(),
        "reviewInterrupted": session.queue.review_interrupted(),
        "checking": session.safety.checking(),
        "previewCount": session.queue.previews().len(),
        "previewLabel": session.queue.preview_label(),
    })
}

pub(crate) fn allowed_without_input(kind: &str) -> bool {
    matches!(kind, "computer.confirm.cancel" | "computer.stop" | "computer.hangup" | "computer.release")
}

#[derive(Clone, Copy, serde::Serialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct FramePolicy {
    pub(crate) needs_frame: bool,
    require_recorded_frame: bool,
}

pub(crate) fn frame_policy(kind: &str) -> FramePolicy {
    FramePolicy {
        needs_frame: !allowed_without_input(kind) && kind != "computer.task.finish",
        require_recorded_frame: kind == "computer.confirm",
    }
}

fn apply(session: &mut Session, request: &Value, permits: &dyn Fn(Scope) -> bool) -> Reply {
    let gate = field(request, "gate")?;
    let input = flag(gate, "input")?;
    let frame = flag(gate, "frame")?;
    let reviewing = gate.get("reviewing").map_or(Ok(false), |_| flag(gate, "reviewing"))?;
    let reviewed = gate.get("reviewed").map_or(Ok(false), |_| flag(gate, "reviewed"))?;
    let inspection = match gate.get("inspectionID") {
        None | Some(Value::Null) => None,
        Some(_) => Some(text(gate, "inspectionID")?),
    };
    let stale: Vec<&str> = gate
        .get("stale")
        .and_then(Value::as_array)
        .ok_or_else(|| bad("gate.stale must be an array"))?
        .iter()
        .map(|id| id.as_str().ok_or_else(|| bad("gate.stale must hold strings")))
        .collect::<Result<_, _>>()?;
    let now_ntp = whole(request, "nowNtp")?;
    let updates = updates(request)?;
    let Session { queue, freshness, .. } = session;
    let change = queue.apply_with_inspection(&updates, inspection, |command| {
        if !input {
            return allowed_without_input(&command.kind);
        }
        if !permits(Scope::of(&command.kind)) && !allowed_without_input(&command.kind) {
            freshness.lose(command, now_ntp);
            return false;
        }
        if !frame_policy(&command.kind).needs_frame {
            return true;
        }
        if !frame || stale.contains(&command.id.as_str()) {
            return false;
        }
        if command.partial {
            return freshness.current(command, now_ntp);
        }
        let accepted = freshness.accepts(command, now_ntp);
        if !accepted && freshness.interrupted(command) {
            freshness.lose(command, now_ntp);
        }
        accepted
    })?;
    if !input || reviewing {
        queue.clear_previews();
    } else if !frame || session.safety.checking() {
        queue.suspend_previews();
    }
    queue.keep_previews(permits);
    let cancellation = if reviewing { queue.take_review_cancellation() } else { None };
    let stop = queue.has_stop();
    Ok(json!({
        "cancelActive": change.cancel_active,
        "cancelInspection": change.cancel_inspection,
        "cancelReview": reviewing && (cancellation.is_some() || stop || change.cancel_active),
        "reviewCancellation": optional(cancellation),
        "invalidateReview": reviewed && (change.invalidate_pointer || !change.skipped.is_empty() || stop),
        "invalidatePointer": change.invalidate_pointer,
        "skipped": commands(&change.skipped),
    }))
}

fn on_session(session: &mut Session, op: &str, request: &Value, permits: &dyn Fn(Scope) -> bool) -> Reply {
    match op {
        "batch" => Ok(json!(session.queue.accept_batch(request.get("seq"))?)),
        "apply" => apply(session, request, permits),
        "safety" => {
            let stop = session.safety.update(object(request, "event")?)?;
            Ok(stop.map_or(Value::Null, |stop| json!(stop.name())))
        }
        "track" => {
            session.receipts.track(text(request, "id")?)?;
            Ok(Value::Null)
        }
        "accept" => {
            let latest = request.get("latest").and_then(Value::as_bool).unwrap_or(false);
            Ok(json!(session.receipts.accept(object(request, "event")?, latest)))
        }
        "clearReceipts" => {
            session.receipts.clear();
            Ok(Value::Null)
        }
        "interrupt" => {
            session.freshness.interrupt(whole(request, "nowNtp")?);
            Ok(Value::Null)
        }
        "reviewApproved" => Ok(confirm::approved(session, whole(request, "nowNtp")?)),
        "fresh" => Ok(json!(session.freshness.accepts(&command(request)?, whole(request, "nowNtp")?))),
        "startNext" => Ok(optional(session.queue.start_next())),
        "endActive" => {
            session.queue.end_active();
            Ok(Value::Null)
        }
        "interruptTyping" => Ok(commands(&session.queue.interrupt_typing(text(request, "id")?, text(request, "status")?, text(request, "code")?))),
        "takeReviewCancellation" => Ok(optional(session.queue.take_review_cancellation())),
        "drain" => Ok(commands(&session.queue.drain_with(request.get("code").and_then(Value::as_str)))),
        "yield" => {
            let activity = Activity::from_raw(whole(request, "activity")?).ok_or_else(|| bad("unknown activity"))?;
            let dropped = session.queue.yield_to(activity, text(request, "code")?);
            for command in &dropped {
                session.freshness.lose(command, i64::MAX);
            }
            Ok(json!({"skipped": commands(&dropped), "releaseKeys": activity.releases_keys()}))
        }
        "fail" => {
            let reason = text(request, "reason")?;
            let reason = fault::Reason::parse(reason).ok_or_else(|| bad(format!("unknown reason {reason}")))?;
            Ok(fault::settle(session, &command(request)?, reason, flag(request, "reviewed")?, whole(request, "nowNtp")?))
        }
        "clearPreviews" => {
            session.queue.clear_previews();
            Ok(Value::Null)
        }
        "suspendPreviews" => {
            session.queue.suspend_previews();
            Ok(Value::Null)
        }
        "previews" => Ok(session.queue.previews().iter().map(preview::Preview::to_json).collect()),
        "draft" => Ok(session.queue.draft().unwrap_or(Value::Null)),
        "marks" => {
            let frame = frame(field(request, "frame")?)?;
            Ok(preview::marks(session.queue.previews(), &frame).iter().map(preview::Mark::to_json).collect())
        }
        "state" => Ok(Value::Null),
        _ => stateless(op, request),
    }
}

fn frame(value: &Value) -> Result<Frame, Error> {
    let bounds = value.get("bounds").and_then(Value::as_array).filter(|b| b.len() == 4);
    let bounds = bounds.ok_or_else(|| bad("frame.bounds must be [x, y, width, height]"))?;
    let at = |i: usize| number(bounds.get(i)).ok_or_else(|| bad("frame.bounds must hold numbers"));
    Ok(Frame { width: whole(value, "width")?, height: whole(value, "height")?, bounds: (at(0)?, at(1)?, at(2)?, at(3)?) })
}

fn platform(request: &Value) -> Result<Platform, Error> {
    Platform::parse(text(request, "platform")?).ok_or_else(|| bad("platform must be macos or windows"))
}

fn pointer(request: &Value) -> Result<Option<(i64, i64)>, Error> {
    match request.get("pointer") {
        None | Some(Value::Null) => Ok(None),
        Some(Value::Array(pair)) if pair.len() == 2 => match (integer(pair.first()), integer(pair.get(1))) {
            (Some(x), Some(y)) => Ok(Some((x, y))),
            _ => Err(bad("pointer must hold integers")),
        },
        Some(_) => Err(bad("pointer must be [x, y] or null")),
    }
}

fn stateless(op: &str, request: &Value) -> Reply {
    match op {
        "captures" => {
            let updates = updates(request)?;
            Ok(updates
                .iter()
                .filter_map(|update| Command::from_update(update).or_else(|| Command::opening_text(update)).or_else(|| Command::opening_ink(update)))
                .map(|command| {
                    let policy = frame_policy(&command.kind);
                    json!({
                        "id": command.id, "type": command.kind, "captureNTP": command.capture_ntp,
                        "invalidCapture": command.invalid_capture, "needsFrame": policy.needs_frame,
                        "requireRecordedFrame": policy.require_recorded_frame,
                    })
                })
                .collect())
        }
        "parse" => Ok(optional(Command::from_update(object(request, "update")?))),
        "action" => Ok(command(request)?.action(pointer(request)?, real(request, "now")?, platform(request)?)?),
        "settle" => {
            let held = field(request, "held")?.as_array().ok_or_else(|| bad("held must be an array"))?;
            let action = field(request, "action")?;
            Ok(held::settle(action, held, flag(request, "dragging")?, flag(request, "hotkey")?)?)
        }
        "heldTimeout" => Ok(json!(held::RELEASE_AFTER_SECONDS)),
        "wheelDelta" => {
            let lines = u32::try_from(whole(request, "lines")?).map_err(|_| bad("lines must fit in 32 bits"))?;
            let (delta, carry) = super::wheel::delta(real(request, "points")?, lines, real(request, "carry")?);
            Ok(json!({"delta": delta, "carry": carry}))
        }
        "keyboardPermitted" => Ok(json!(keyboard::Focus::parse(text(request, "focus")?)?.permits_keyboard())),
        "textContinues" => Ok(json!(keyboard::Window::parse(text(request, "window")?)?.continues_text())),
        "textPieces" => {
            Ok(keyboard::pieces(text(request, "text")?).into_iter().map(|piece| json!(piece)).collect())
        }
        "actionKinds" => Ok(json!({"version": ACTION_VERSION, "kinds": ACTION_KINDS})),
        "coordinate" => Ok(json!(command(request)?.coordinate(text(request, "axis")?, whole(request, "origin")?)?)),
        "displayIntent" => Ok(Command::display_intent(object(request, "fields")?, pointer(request)?)?),
        "integer" => {
            let fallback = match request.get("fallback") {
                None | Some(Value::Null) => None,
                _ => Some(whole(request, "fallback")?),
            };
            Ok(json!(command(request)?.integer(text(request, "name")?, fallback)?))
        }
        "key" => Ok(command(request)?.press(platform(request)?)?),
        "delay" => Ok(json!(command(request)?.delay(real(request, "now")?)?)),
        "confirmRequest" => {
            let size = field(request, "frame")?;
            let found = confirm::request(&command(request)?, whole(size, "width")?, whole(size, "height")?, flag(request, "holding")?);
            Ok(found.map_or(Value::Null, |r| r.to_json()))
        }
        "confirmCancelValid" => Ok(json!(confirm::cancel_is_valid(&command(request)?))),
        "reviewPermits" => {
            let target = (whole(request, "targetX")?, whole(request, "targetY")?);
            Ok(json!(confirm::permits(&command(request)?, target, flag(request, "atTarget")?)))
        }
        "reviewDecide" => {
            let decision = outcome(request, "decision")?.ok_or_else(|| bad("missing decision"))?;
            let decided = confirm::decide(outcome(request, "outcome")?, decision, real(request, "deadline")?, real(request, "now")?);
            Ok(decided.map_or(Value::Null, |o| json!(o.name())))
        }
        "reviewCheck" => {
            let checked =
                confirm::check(outcome(request, "outcome")?, real(request, "deadline")?, real(request, "now")?, flag(request, "current")?);
            Ok(checked.map_or(Value::Null, |o| {
                let mut result = o.result();
                result["outcome"] = json!(o.name());
                result
            }))
        }
        "fixtureTranscript" => {
            let fixture = field(request, "fixture")?;
            super::fixture::transcript(fixture).map(Value::Array).map_err(Error::Bad)
        }
        _ => Err(bad(format!("unknown op {op} (or it needs a session handle)"))),
    }
}

/// Runs one request against `session` (or a stateless op when `None`).
pub fn call(session: Option<&mut Session>, request: &Value) -> Value {
    controlled_call(session, request, &|_| true)
}

pub(crate) fn controlled_call(session: Option<&mut Session>, request: &Value, permits: &dyn Fn(Scope) -> bool) -> Value {
    let op = request.get("op").and_then(Value::as_str);
    let (reply, state) = match (op, session) {
        (None, session) => (Err(bad("missing op")), session.map(|s| state(s))),
        (Some(op), Some(session)) => {
            let reply = on_session(session, op, request, permits);
            (reply, Some(state(session)))
        }
        (Some(op), None) => (stateless(op, request), None),
    };
    let mut response = match reply {
        Ok(value) => json!({ "ok": value }),
        Err(Error::Failure(failure)) => json!({ "error": failure.name() }),
        Err(Error::Bad(message)) => json!({ "error": "badRequest", "message": message }),
    };
    if let Some(state) = state {
        response["state"] = state;
    }
    response
}
