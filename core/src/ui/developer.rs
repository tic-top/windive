use serde_json::{Value, json};

use super::copy::text;
use super::settings::{number, row};
use crate::inspection::geometry::Size;
use crate::inspection::scale::Scale;
use crate::recording::{ROTATION_MAXIMUM, TRAILING_MAXIMUM};
use crate::session_info::Platform;
use crate::settings::store::{FRAME_RATE, FRAME_RATES, QUALITY, QUIET_PERIODS, Stored, TOP_OFFSET_MAXIMUM};

const QUIET_PERIOD_SHOWN_MAXIMUM: f64 = 60_000.0;

#[derive(Clone, Copy, Default)]
pub struct Screen {
    pub native: Option<Size>,
    pub fps: Option<f64>,
    pub recording_busy: bool,
}

fn capture(stored: &Stored, screen: Screen) -> Vec<Value> {
    let current = stored.video_scale(None);
    let offered = |scale: &Scale| *scale == current || screen.native.is_none_or(|native| scale.available(native));
    let mut scale = row("videoScale", "choice", json!(current.id()), "nextSession");
    scale["options"] =
        Scale::ALL.into_iter().filter(offered).map(|scale| json!({"id": scale.id(), "title": scale.title()})).collect();
    let match_display = match screen.fps {
        Some(fps) => text("settings.frameRate.displayLimit", &[("fps", json!(format!("{fps:.0}")))]),
        None => text("settings.frameRate.display", &[]),
    };
    let titles = [match_display, text("settings.frameRate.fixed", &[])];
    let mut rate = row("frameRate", "choice", json!(FRAME_RATES[usize::from(!stored.flag("frameRate", false))]), "nextSession");
    rate["options"] = FRAME_RATES.iter().zip(titles).map(|(id, title)| json!({"id": id, "title": title})).collect();
    vec![
        scale,
        number("videoQuality", stored.video_quality(), QUALITY.0, QUALITY.1),
        rate,
        number("fixedFrameRate", stored.fixed_frame_rate(), FRAME_RATE.0, FRAME_RATE.1),
    ]
}

fn section(name: &str, rows: Vec<Value>) -> Vec<Value> {
    let title = text(&format!("developer.section.{name}"), &[]);
    rows.into_iter()
        .map(|mut row| {
            row["section"] = json!(title);
            row
        })
        .collect()
}

pub fn rows(stored: &Stored, screen: Screen) -> Vec<Value> {
    let mut offset = number("composerTopOffset", stored.composer_top_offset(), 0.0, TOP_OFFSET_MAXIMUM);
    offset["effect"] = json!("placeComposer");
    let mut input = vec![offset];
    input.extend(QUIET_PERIODS.map(|id| number(id, stored.quiet_period(id), 0.0, QUIET_PERIOD_SHOWN_MAXIMUM)));
    let mut delay = number("textEventDelay", stored.text_event_delay(), 0.0, QUIET_PERIOD_SHOWN_MAXIMUM);
    delay["effect"] = json!("none");
    input.push(delay);
    let keep = row("keepSession", "toggle", json!(stored.flag("keepSession", false)), "none");
    if stored.platform == Platform::MacOS {
        input.push(row("inputStatus", "toggle", json!(stored.flag("inputStatus", false)), "none"));
    }
    let notes = row("notesOnTop", "toggle", json!(stored.flag("notesOnTop", false)), "none");
    [
        section("capture", capture(stored, screen)),
        section("recording", recording(stored, screen.recording_busy)),
        section("input", input),
        section("session", vec![keep]),
        section("notes", vec![notes]),
    ]
    .concat()
}

fn recording(stored: &Stored, busy: bool) -> Vec<Value> {
    let rotates = stored.flag("rotateVideoFiles", false);
    let locked = if busy {
        Some("settings.recording.locked")
    } else if stored.flag("saveVideo", false) {
        None
    } else {
        Some("settings.recording.off")
    };
    let mut rows = vec![
        number("recordingTrailing", stored.recording_trailing(), 0.0, TRAILING_MAXIMUM),
        row("rotateVideoFiles", "toggle", json!(rotates), "nextSession"),
    ];
    let mut rotation = number("recordingRotation", stored.recording_rotation(), 1.0, ROTATION_MAXIMUM);
    rotation["hidden"] = json!(!rotates);
    rows.push(rotation);
    if let Some(locked) = locked {
        rows.iter_mut().for_each(|row| row["locked"] = json!(text(locked, &[])));
    }
    rows
}

const COPIED_SECONDS: f64 = 1.5;

pub fn session_id(id: Option<&str>, copied: bool) -> Value {
    let Some(id) = id.filter(|id| !id.is_empty()) else { return Value::Null };
    let state = if copied { "session.id.copied" } else { "session.id.copy" };
    json!({"title": text("session.id", &[]), "id": id, "copied": copied, "label": text(state, &[]), "revertsAfter": COPIED_SECONDS})
}

pub fn page(stored: &Stored, screen: Screen) -> Value {
    json!({
        "visible": stored.flag("showDeveloper", false),
        "title": text("developer.title", &[]),
        "rows": rows(stored, screen),
    })
}
